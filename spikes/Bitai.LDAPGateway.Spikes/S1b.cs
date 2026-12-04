// Spike S1b: broker outage, alternate exchange, quorum queue, publisher-confirm default. Disposable broker via Testcontainers
// (never touches the developer's RabbitMQ). PostgreSQL: the developer's instance, schema spike_s1b.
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

public static class S1b
{
    public static async Task RunAsync(IConfiguration config)
    {
        var pg = config["Postgres:ConnectionString"]!;
        const string Schema = "spike_s1b";
        const string Exchange = "spike2.events";
        const string Unrouted = "spike2.unrouted";

        var broker = new RabbitMqBuilder("rabbitmq:4-management")
            .WithUsername("tester").WithPassword("tester123")
            .WithPortBinding(5673, 5672).WithPortBinding(15673, 15672)
            .Build();
        await broker.StartAsync();
        Console.WriteLine("[s1b] disposable broker up on 5673/15673");

        using var http = new HttpClient { BaseAddress = new Uri("http://localhost:15673/") };
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.ASCII.GetBytes("tester:tester123")));

        async Task Put(string path, string json)
        {
            for (var i = 0; i < 20; i++)
            {
                try { var r = await http.PutAsync(path, new StringContent(json, Encoding.UTF8, "application/json")); if (r.IsSuccessStatusCode) return; }
                catch { }
                await Task.Delay(1000);
            }
            throw new InvalidOperationException("PUT failed " + path);
        }
        async Task Post(string path, string json) => await http.PostAsync(path, new StringContent(json, Encoding.UTF8, "application/json"));
        async Task<int> Count(string q)
        {
            try
            {
                var r = await http.GetAsync($"api/queues/%2F/{q}");
                if (!r.IsSuccessStatusCode) return -1;
                using var d = JsonDocument.Parse(await r.Content.ReadAsStringAsync());
                return d.RootElement.TryGetProperty("messages", out var m) ? m.GetInt32() : 0;
            }
            catch { return -2; }
        }
        async Task<long> Scalar(string sql)
        {
            await using var c = new NpgsqlConnection(pg); await c.OpenAsync();
            await using var cmd = new NpgsqlCommand(sql, c);
            return Convert.ToInt64(await cmd.ExecuteScalarAsync());
        }
        async Task Exec(string sql)
        {
            await using var c = new NpgsqlConnection(pg); await c.OpenAsync();
            await using var cmd = new NpgsqlCommand(sql, c); await cmd.ExecuteNonQueryAsync();
        }

        await Exec($"drop schema if exists {Schema} cascade; create schema {Schema};");
        await Exec($"create table {Schema}.intent(event_id uuid primary key, status text not null);");

        // IaC-style topology: unrouted exchange + catch-all queue + a quorum "consumer" queue bound to account.corp.*.created.
        await Put("api/exchanges/%2F/" + Unrouted, "{\"type\":\"fanout\",\"durable\":true}");
        await Put("api/queues/%2F/spike2-catchall", "{\"durable\":true,\"arguments\":{\"x-queue-type\":\"quorum\"}}");
        await Post($"api/bindings/%2F/e/{Unrouted}/q/spike2-catchall", "{\"routing_key\":\"\"}");
        await Put("api/queues/%2F/spike2-consumer", "{\"durable\":true,\"arguments\":{\"x-queue-type\":\"quorum\"}}");

        using var host = await Host.CreateDefaultBuilder()
            .ConfigureLogging(l => l.SetMinimumLevel(LogLevel.Warning))
            .UseWolverine(opts =>
            {
                opts.UseRabbitMq(new Uri("amqp://tester:tester123@localhost:5673/")).AutoProvision();
                opts.PersistMessagesWithPostgresql(pg, Schema + "_wolverine");
                opts.PublishMessage<SpikeEvent>()
                    .ToRabbitTopics(Exchange, e =>
                    {
                        e.ExchangeType = Wolverine.RabbitMQ.ExchangeType.Topic;
                        e.IsDurable = true;
                        e.Arguments["alternate-exchange"] = Unrouted;
                    })
                    .UseDurableOutbox();
            })
            .StartAsync();

        await Post($"api/bindings/%2F/e/{Exchange}/q/spike2-consumer", "{\"routing_key\":\"account.corp.*.created\"}");

        async Task Publish(string key)
        {
            await using var scope = host.Services.CreateAsyncScope();
            var ctx = (Wolverine.Runtime.MessageContext)scope.ServiceProvider.GetRequiredService<IMessageContext>();
            var runtime = scope.ServiceProvider.GetRequiredService<Wolverine.Runtime.IWolverineRuntime>();
            var db = (IMessageDatabase)runtime.Storage;
            await using var conn = new NpgsqlConnection(pg); await conn.OpenAsync();
            await using var tx = await conn.BeginTransactionAsync();
            await ctx.EnlistInOutboxAsync(new DatabaseEnvelopeTransaction(db, tx));
            await ctx.BroadcastToTopicAsync(key, new SpikeEvent(Guid.NewGuid()));
            await tx.CommitAsync();
            try { await ctx.FlushOutgoingMessagesAsync(); } catch (Exception e) { Console.WriteLine("   flush threw (expected while broker down): " + e.GetType().Name); }
        }
        async Task WaitFor(Func<Task<bool>> cond, int seconds) { var sw = System.Diagnostics.Stopwatch.StartNew(); while (sw.Elapsed.TotalSeconds < seconds && !await cond()) await Task.Delay(500); }

        var outgoing = $"select count(*) from {Schema}_wolverine.wolverine_outgoing_envelopes";

        // 1) Routable message -> quorum consumer queue.
        await Publish("account.corp.users.created");
        await WaitFor(async () => await Count("spike2-consumer") == 1, 30);
        Console.WriteLine($"[1 routable] consumerQueue={await Count("spike2-consumer")} catchAll={await Count("spike2-catchall")} outbox={await Scalar(outgoing)}");

        // 2) Unroutable message (no binding matches) -> alternate exchange -> catch-all queue.
        await Publish("account.corp.users.deleted");
        await WaitFor(async () => await Count("spike2-catchall") == 1, 30);
        Console.WriteLine($"[2 unroutable] consumerQueue={await Count("spike2-consumer")} catchAll={await Count("spike2-catchall")} outbox={await Scalar(outgoing)}");

        // 3) Broker stopped: the event is committed to the outbox, not lost; broker restarted -> delivered.
        await broker.StopAsync();
        Console.WriteLine("[3 outage] broker stopped");
        await Publish("account.corp.users.created");
        await Task.Delay(3000);
        Console.WriteLine($"[3 outage] outbox rows while broker is down = {await Scalar(outgoing)} (expected >= 1)");
        await broker.StartAsync();
        Console.WriteLine("[3 outage] broker restarted");
        var swo = System.Diagnostics.Stopwatch.StartNew();
        await WaitFor(async () => await Count("spike2-consumer") == 2 && await Scalar(outgoing) == 0, 120);
        Console.WriteLine($"[3 outage] after {swo.Elapsed.TotalSeconds:F0}s: consumerQueue={await Count("spike2-consumer")} outbox={await Scalar(outgoing)} (durable queue contents survive restart: {(await Count("spike2-consumer") >= 2)})");

        // 4) Outbox table columns (for outbox_oldest_message_age metric).
        await using (var c = new NpgsqlConnection(pg))
        {
            await c.OpenAsync();
            await using var cmd = new NpgsqlCommand($"select column_name || ':' || data_type from information_schema.columns where table_schema='{Schema}_wolverine' and table_name='wolverine_outgoing_envelopes' order by ordinal_position", c);
            await using var rd = await cmd.ExecuteReaderAsync();
            var cols = new List<string>(); while (await rd.ReadAsync()) cols.Add(rd.GetString(0));
            Console.WriteLine("[4 outbox columns] " + string.Join(", ", cols));
        }

        await host.StopAsync();
        await broker.DisposeAsync();
    }
}
