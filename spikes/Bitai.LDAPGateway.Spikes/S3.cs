// Spike S3: lease + heartbeat + fencing + first-hand-evidence precedence, against real PostgreSQL, with 3 concurrent reconcilers
// (≈ 3 gateway instances). The LDAP call is simulated by a delay (it cannot be cancelled from outside, like the real one).
// Time-compressed lease: lease = 30 s, heartbeat = lease / 3 = 10 s, reconciler lease = 10 s. LDAP durations: 25 / 60 / 120 s.
using System.Collections.Concurrent;
using Microsoft.Extensions.Configuration;
using Npgsql;

public static class S3
{
    const string Sc = "spike_s3";
    const int LeaseSeconds = 30;
    static readonly TimeSpan HeartbeatInterval = TimeSpan.FromSeconds(LeaseSeconds / 3.0);

    public static async Task RunAsync(IConfiguration config)
    {
        var ds = NpgsqlDataSource.Create(config["Postgres:ConnectionString"]!);
        var applied = new ConcurrentDictionary<Guid, bool>(); // "directory state": set when the simulated LDAP call completes

        async Task<int> Exec(string sql, params (string, object)[] ps)
        {
            await using var cmd = ds.CreateCommand(sql);
            foreach (var (n, v) in ps) cmd.Parameters.AddWithValue(n, v);
            return await cmd.ExecuteNonQueryAsync();
        }
        async Task<T> Scalar<T>(string sql, params (string, object)[] ps)
        {
            await using var cmd = ds.CreateCommand(sql);
            foreach (var (n, v) in ps) cmd.Parameters.AddWithValue(n, v);
            return (T)Convert.ChangeType((await cmd.ExecuteScalarAsync())!, typeof(T));
        }

        await Exec($"drop schema if exists {Sc} cascade; create schema {Sc};");
        await Exec($@"create table {Sc}.intent(
            event_id uuid primary key, status text not null, lease_token uuid not null, lease_owner text not null,
            lease_until timestamptz not null, attempt_count int not null default 0, ambiguous boolean not null default false,
            created_utc timestamptz not null default now(), confirmed_utc timestamptz null);
          create index on {Sc}.intent(status, lease_until);
          create table {Sc}.emitted(event_id uuid primary key, source text not null, at timestamptz not null default now());");

        var results = new ConcurrentDictionary<string, string>();
        var sw = System.Diagnostics.Stopwatch.StartNew();

        // ---- handler (what the gateway handler would do) -------------------------------------------------------------------
        async Task Handler(string name, int ldapSeconds, bool heartbeatBroken)
        {
            var id = Guid.NewGuid();
            var token = Guid.NewGuid();
            await Exec($"insert into {Sc}.intent(event_id,status,lease_token,lease_owner,lease_until) values (@id,'Pending',@t,@o, now() + make_interval(secs => @l))",
                ("id", id), ("t", token), ("o", name), ("l", (double)LeaseSeconds));

            int renewals = 0, hbErrors = 0; var leaseLost = false;
            using var stop = new CancellationTokenSource();
            var heartbeat = Task.Run(async () =>
            {
                using var timer = new PeriodicTimer(HeartbeatInterval);
                try
                {
                    while (await timer.WaitForNextTickAsync(stop.Token))
                    {
                        try
                        {
                            if (heartbeatBroken) throw new TimeoutException("simulated slow/unavailable PostgreSQL");
                            var rows = await Exec($"update {Sc}.intent set lease_until = now() + make_interval(secs => @l) where event_id=@id and lease_token=@t and status in ('Pending','Processing')",
                                ("l", (double)LeaseSeconds), ("id", id), ("t", token));
                            if (rows == 1) renewals++; else leaseLost = true; // best-effort: never cancels the LDAP call
                        }
                        catch (OperationCanceledException) { throw; }
                        catch (Exception) { hbErrors++; }
                    }
                }
                catch (OperationCanceledException) { }
            });

            // The LDAP call: not cancellable by the heartbeat or by the lease.
            await Task.Delay(TimeSpan.FromSeconds(ldapSeconds));
            applied[id] = true;
            var ldapDone = sw.Elapsed.TotalSeconds;
            stop.Cancel(); await heartbeat;

            // Confirm with the precedence rule: first-hand evidence wins from Pending / Processing / Abandoned (never from Failed/Confirmed).
            await using var conn = await ds.OpenConnectionAsync();
            await using var tx = await conn.BeginTransactionAsync();
            await using (var up = new NpgsqlCommand($"update {Sc}.intent set status='Confirmed', ambiguous=false, confirmed_utc=now() where event_id=@id and status in ('Pending','Processing','Abandoned')", conn, tx))
            {
                up.Parameters.AddWithValue("id", id);
                var rows = await up.ExecuteNonQueryAsync();
                if (rows == 1)
                {
                    await using var ins = new NpgsqlCommand($"insert into {Sc}.emitted(event_id,source) values (@id,'handler')", conn, tx);
                    ins.Parameters.AddWithValue("id", id);
                    await ins.ExecuteNonQueryAsync(); // stands for "enqueue the event in the Outbox in the same transaction"
                }
            }
            await tx.CommitAsync();
            results[name] = $"ldapSeconds={ldapSeconds} ldapCompletedAt={ldapDone:F0}s heartbeatBroken={heartbeatBroken} renewals={renewals} heartbeatErrors={hbErrors} leaseLostSeenByHandler={leaseLost} id={id}";
        }

        // ---- reconciler (one per simulated gateway instance) ----------------------------------------------------------------
        var reconcilerStop = new CancellationTokenSource();
        async Task Reconciler(string name)
        {
            while (!reconcilerStop.IsCancellationRequested)
            {
                var picked = new List<(Guid id, Guid token)>();
                await using (var conn = await ds.OpenConnectionAsync())
                await using (var tx = await conn.BeginTransactionAsync())
                {
                    var ids = new List<Guid>();
                    await using (var sel = new NpgsqlCommand($"select event_id from {Sc}.intent where status in ('Pending','Processing') and lease_until < now() order by created_utc limit 10 for update skip locked", conn, tx))
                    await using (var rd = await sel.ExecuteReaderAsync()) while (await rd.ReadAsync()) ids.Add(rd.GetGuid(0));
                    foreach (var id in ids)
                    {
                        var t = Guid.NewGuid();
                        await using var up = new NpgsqlCommand($"update {Sc}.intent set status='Processing', lease_token=@t, lease_owner=@o, lease_until=now()+interval '10 seconds', attempt_count=attempt_count+1 where event_id=@id", conn, tx);
                        up.Parameters.AddWithValue("t", t); up.Parameters.AddWithValue("o", name); up.Parameters.AddWithValue("id", id);
                        await up.ExecuteNonQueryAsync();
                        picked.Add((id, t));
                    }
                    await tx.CommitAsync();
                }
                foreach (var (id, t) in picked)
                {
                    if (applied.ContainsKey(id)) // "directory shows the change" -> confirm, ambiguous, same txn as the Outbox row
                    {
                        await using var conn = await ds.OpenConnectionAsync();
                        await using var tx = await conn.BeginTransactionAsync();
                        await using var up = new NpgsqlCommand($"update {Sc}.intent set status='Confirmed', ambiguous=true, confirmed_utc=now() where event_id=@id and lease_token=@t and status='Processing'", conn, tx);
                        up.Parameters.AddWithValue("id", id); up.Parameters.AddWithValue("t", t);
                        if (await up.ExecuteNonQueryAsync() == 1)
                        {
                            await using var ins = new NpgsqlCommand($"insert into {Sc}.emitted(event_id,source) values (@id,@s)", conn, tx);
                            ins.Parameters.AddWithValue("id", id); ins.Parameters.AddWithValue("s", name);
                            await ins.ExecuteNonQueryAsync();
                        }
                        await tx.CommitAsync();
                    }
                    else // "directory shows nothing yet" -> heuristic decision: Abandoned (a late handler may still override it)
                    {
                        await Exec($"update {Sc}.intent set status='Abandoned', ambiguous=true where event_id=@id and lease_token=@t and status='Processing'", ("id", id), ("t", t));
                    }
                }
                try { await Task.Delay(1000, reconcilerStop.Token); } catch (OperationCanceledException) { }
            }
        }

        // Dead handler: lease already expired, directory already changed (crash after LDAP). 3 reconcilers race for it.
        var deadId = Guid.NewGuid();
        applied[deadId] = true;
        await Exec($"insert into {Sc}.intent(event_id,status,lease_token,lease_owner,lease_until) values (@id,'Pending',@t,'crashed-handler', now() - interval '1 minute')", ("id", deadId), ("t", Guid.NewGuid()));

        var recs = new[] { Reconciler("reconciler-A"), Reconciler("reconciler-B"), Reconciler("reconciler-C") };
        Console.WriteLine($"[s3] lease={LeaseSeconds}s heartbeat={HeartbeatInterval.TotalSeconds:F0}s; running 4 handlers concurrently + 3 reconcilers (≈125 s)...");
        await Task.WhenAll(
            Handler("S3-1 ldap 25s", 25, false),
            Handler("S3-2 ldap 60s", 60, false),
            Handler("S3-3 ldap 120s", 120, false),
            Handler("S3-4 ldap 60s heartbeat BROKEN", 60, true));
        await Task.Delay(3000);
        reconcilerStop.Cancel(); await Task.WhenAll(recs);

        // ---- report -----------------------------------------------------------------------------------------------------------
        foreach (var kv in results.OrderBy(k => k.Key))
        {
            var id = Guid.Parse(kv.Value[(kv.Value.LastIndexOf("id=") + 3)..]);
            await using var cmd = ds.CreateCommand($"select i.status, i.ambiguous, i.attempt_count, i.lease_owner, (select string_agg(source, ',') from {Sc}.emitted e where e.event_id=i.event_id), (select count(*) from {Sc}.emitted e where e.event_id=i.event_id) from {Sc}.intent i where i.event_id=@id");
            cmd.Parameters.AddWithValue("id", id);
            await using var rd = await cmd.ExecuteReaderAsync(); await rd.ReadAsync();
            Console.WriteLine($"[{kv.Key}] {kv.Value[..kv.Value.LastIndexOf(" id=")]} => status={rd.GetString(0)} ambiguous={rd.GetBoolean(1)} reconcilerPicks={rd.GetInt32(2)} leaseOwner={rd.GetString(3)} emittedBy={rd.GetString(4)} eventsEmitted={rd.GetInt64(5)}");
        }
        await using (var cmd = ds.CreateCommand($"select status, ambiguous, attempt_count, lease_owner, (select string_agg(source, ',') from {Sc}.emitted e where e.event_id=i.event_id), (select count(*) from {Sc}.emitted e where e.event_id=i.event_id) from {Sc}.intent i where event_id=@id"))
        {
            cmd.Parameters.AddWithValue("id", deadId);
            await using var rd = await cmd.ExecuteReaderAsync(); await rd.ReadAsync();
            Console.WriteLine($"[S3-5 crashed handler, 3 racing reconcilers] => status={rd.GetString(0)} ambiguous={rd.GetBoolean(1)} reconcilerPicks={rd.GetInt32(2)} leaseOwner={rd.GetString(3)} emittedBy={rd.GetString(4)} eventsEmitted={rd.GetInt64(5)}");
        }
        Console.WriteLine($"[s3] total emitted rows={await Scalar<long>($"select count(*) from {Sc}.emitted")} for {await Scalar<long>($"select count(*) from {Sc}.intent")} intents (expected: equal, i.e. exactly one event per intent)");
    }
}
