// Spike S4: Outbox backlog behaviour. N messages are persisted in the Wolverine outbox while the broker is DOWN, the service is
// restarted (worst case: recovery from the database), the broker comes back, and the drain rate / query cost are measured.
// Disposable broker via Testcontainers (ports 5674/15674); PostgreSQL: developer's instance, schema spike_s4.
using System.Diagnostics;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;
using Testcontainers.RabbitMq;
using Wolverine;
using Wolverine.Persistence.Durability;
using Wolverine.Postgresql;
using Wolverine.RabbitMQ;
using Wolverine.RDBMS;

public static class S4
{
    public static async Task RunAsync(IConfiguration config, int n, bool tuned = false)
    {
        var pg = config["Postgres:ConnectionString"]!;
        const string Sc = "spike_s4";
        const string Exchange = "spike4.events";
        const string Queue = "spike4-consumer";
        var outgoing = $"{Sc}_wolverine.wolverine_outgoing_envelopes";

        var broker = new RabbitMqBuilder("rabbitmq:4-management").WithUsername("tester").WithPassword("tester123")
            .WithPortBinding(5674, 5672).WithPortBinding(15674, 15672).Build();
        await broker.StartAsync();
        using var http = new HttpClient { BaseAddress = new Uri("http://localhost:15674/") };
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.ASCII.GetBytes("tester:tester123")));

        async Task Retry(Func<Task<HttpResponseMessage>> call)
        {
            for (var i = 0; i < 30; i++) { try { var r = await call(); if (r.IsSuccessStatusCode) return; } catch { } await Task.Delay(1000); }
            throw new InvalidOperationException("management call failed");
        }
        async Task<int> QueueCount()
        {
            try { var r = await http.GetAsync($"api/queues/%2F/{Queue}"); if (!r.IsSuccessStatusCode) return -1; using var d = JsonDocument.Parse(await r.Content.ReadAsStringAsync()); return d.RootElement.GetProperty("messages").GetInt32(); }
            catch { return -2; }
        }
        async Task<T> Scalar<T>(string sql)
        {
            await using var c = new NpgsqlConnection(pg); await c.OpenAsync();
            await using var cmd = new NpgsqlCommand(sql, c) { CommandTimeout = 300 };
            return (T)Convert.ChangeType((await cmd.ExecuteScalarAsync())!, typeof(T));
        }
        async Task Exec(string sql) { await using var c = new NpgsqlConnection(pg); await c.OpenAsync(); await using var cmd = new NpgsqlCommand(sql, c) { CommandTimeout = 300 }; await cmd.ExecuteNonQueryAsync(); }
        async Task<double> Timed(string label, Func<Task<string>> q) { var sw = Stopwatch.StartNew(); var r = await q(); Console.WriteLine($"   [query] {label}: {sw.Elapsed.TotalMilliseconds:F0} ms -> {r}"); return sw.Elapsed.TotalMilliseconds; }

        async Task<IHost> BuildHost() => await Host.CreateDefaultBuilder()
            .ConfigureLogging(l => l.SetMinimumLevel(LogLevel.Critical))
            .UseWolverine(opts =>
            {
                opts.UseRabbitMq(new Uri("amqp://tester:tester123@localhost:5674/")).AutoProvision();
                opts.PersistMessagesWithPostgresql(pg, Sc + "_wolverine");
                if (tuned) { opts.Durability.RecoveryBatchSize = 5000; opts.Durability.StoreOutgoingBatchSize = 1000; opts.Durability.ScheduledJobPollingTime = TimeSpan.FromSeconds(1); }
                opts.PublishMessage<SpikeEvent>().ToRabbitTopics(Exchange, e => { e.ExchangeType = Wolverine.RabbitMQ.ExchangeType.Topic; e.IsDurable = true; }).UseDurableOutbox();
            }).StartAsync();

        async Task InsertBatch(IHost host, int count, bool flush)
        {
            await using var scope = host.Services.CreateAsyncScope();
            var ctx = (Wolverine.Runtime.MessageContext)scope.ServiceProvider.GetRequiredService<IMessageContext>();
            var db = (IMessageDatabase)scope.ServiceProvider.GetRequiredService<Wolverine.Runtime.IWolverineRuntime>().Storage;
            await using var conn = new NpgsqlConnection(pg); await conn.OpenAsync();
            await using var tx = await conn.BeginTransactionAsync();
            await ctx.EnlistInOutboxAsync(new DatabaseEnvelopeTransaction(db, tx));
            var ids = Enumerable.Range(0, count).Select(_ => Guid.NewGuid()).ToArray();
            await using (var cmd = new NpgsqlCommand($"insert into {Sc}.intent(event_id, confirmed_utc) select unnest(@ids), now()", conn, tx))
            { cmd.Parameters.AddWithValue("ids", ids); await cmd.ExecuteNonQueryAsync(); }
            foreach (var id in ids) await ctx.BroadcastToTopicAsync("account.corp.users.created", new SpikeEvent(id));
            await tx.CommitAsync();
            if (flush) await ctx.FlushOutgoingMessagesAsync();
        }

        await Exec($"drop schema if exists {Sc}_wolverine cascade; drop schema if exists {Sc} cascade; create schema {Sc}; create table {Sc}.intent(event_id uuid primary key, confirmed_utc timestamptz not null);");

        // 1) host up, queue bound, then the broker goes DOWN.
        var host1 = await BuildHost();
        await Retry(() => http.PutAsync($"api/queues/%2F/{Queue}", new StringContent("{\"durable\":true,\"arguments\":{\"x-queue-type\":\"quorum\"}}", Encoding.UTF8, "application/json")));
        await Retry(() => http.PostAsync($"api/bindings/%2F/e/{Exchange}/q/{Queue}", new StringContent("{\"routing_key\":\"account.#\"}", Encoding.UTF8, "application/json")));
        await broker.StopAsync();
        Console.WriteLine($"[s4] broker stopped; persisting {n:N0} events in the Outbox (batches of 1000, intent row + outbox row per event, same transaction)");

        // 2) persist N events while the broker is down.
        var sw = Stopwatch.StartNew();
        for (var done = 0; done < n; done += 1000)
        {
            await InsertBatch(host1, Math.Min(1000, n - done), flush: false);
            if ((done / 1000) % 20 == 0) Console.WriteLine($"   persisted {done + 1000:N0} ... {sw.Elapsed.TotalSeconds:F0}s");
        }
        var insertSeconds = sw.Elapsed.TotalSeconds;
        Console.WriteLine($"[s4] persisted {n:N0} events in {insertSeconds:F1}s => {n / insertSeconds:F0} events/s (publish path, broker down, outbox + intent in one transaction)");

        // 3) cost of backlog-size monitoring queries (this is what /health/messaging and the circuit breaker would run).
        Console.WriteLine("[s4] monitoring queries with the backlog in place:");
        await Timed("count(*) outbox", async () => (await Scalar<long>($"select count(*) from {outgoing}")).ToString());
        await Timed("count + max(attempts)", async () => (await Scalar<long>($"select count(*) from {outgoing}")).ToString());
        await Timed("outbox size (table+indexes)", async () => (await Scalar<string>($"select pg_size_pretty(pg_total_relation_size('{outgoing}'))")));
        await Timed("oldest age from the envelope id (ORDER BY id LIMIT 1 uses the PK; id prefix = creation ticks)", async () => await Scalar<string>(
            $"select extract(epoch from (now() at time zone 'utc') - (timestamp '0001-01-01' + ((('x'||substr(replace(id::text,'-',''),1,16))::bit(64)::bigint)/10) * interval '1 microsecond'))::int::text || 's oldest' from (select id from {outgoing} order by id limit 1) t"));
        await Timed("max attempts (stuck signal)", async () => (await Scalar<long>($"select coalesce(max(attempts),0) from {outgoing}")).ToString());
        await Timed("oldest age via approximate: min(confirmed_utc) of intents (no join)", async () => await Scalar<string>($"select extract(epoch from now() - min(confirmed_utc))::int::text || 's' from {Sc}.intent"));

        // 4) worst case: the service restarts with the backlog (recovery from the database), then the broker comes back.
        try { await host1.StopAsync(TimeSpan.FromSeconds(60)); } catch (Exception e) { Console.WriteLine("   host1 stop: " + e.GetType().Name); }
        host1.Dispose();
        await broker.StartAsync();
        await Retry(() => http.GetAsync("api/overview"));
        var q0 = await QueueCount();
        Console.WriteLine($"[s4] broker up again; starting a NEW service instance with {await Scalar<long>($"select count(*) from {outgoing}"):N0} persisted events (queue={q0})");
        sw.Restart();
        var host2 = await BuildHost();
        var lastPrint = -10.0; long last = -1; var stall = Stopwatch.StartNew();
        while (sw.Elapsed < TimeSpan.FromMinutes(20))
        {
            var left = await Scalar<long>($"select count(*) from {outgoing}");
            if (sw.Elapsed.TotalSeconds - lastPrint >= 10) { Console.WriteLine($"   t={sw.Elapsed.TotalSeconds:F0}s outboxLeft={left:N0}"); lastPrint = sw.Elapsed.TotalSeconds; }
            if (left != last) { last = left; stall.Restart(); }
            if (left == 0 || stall.Elapsed > TimeSpan.FromMinutes(3)) break;
            await Task.Delay(1000);
        }
        var drainSeconds = sw.Elapsed.TotalSeconds;
        var leftEnd = await Scalar<long>($"select count(*) from {outgoing}");
        int qn = -9, qprev = -8; for (var k = 0; k < 12 && qn != qprev; k++) { qprev = qn; await Task.Delay(6000); qn = await QueueCount(); }
        Console.WriteLine($"[s4] restart-recovery drain: outboxLeft={leftEnd:N0} after {drainSeconds:F0}s => ~{(n - leftEnd) / drainSeconds:F0} events/s; consumer queue={qn:N0} (expected {n:N0}; duplicates allowed)");

        // 5) steady state: normal operation (insert + flush + broker confirm) with the broker up.
        var m = Math.Min(20000, n);
        var q1 = await QueueCount();
        sw.Restart();
        for (var done = 0; done < m; done += 500) await InsertBatch(host2, Math.Min(500, m - done), flush: true);
        var pub = sw.Elapsed.TotalSeconds;
        while (await Scalar<long>($"select count(*) from {outgoing}") > 0 && sw.Elapsed.TotalSeconds < 300) await Task.Delay(500);
        Console.WriteLine($"[s4] steady state {m:N0} events: persisted in {pub:F1}s ({m / pub:F0}/s), fully delivered after {sw.Elapsed.TotalSeconds:F1}s ({m / sw.Elapsed.TotalSeconds:F0}/s end-to-end)");

        try { await host2.StopAsync(TimeSpan.FromSeconds(30)); } catch { }
        await broker.DisposeAsync();
    }
}
