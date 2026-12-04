// Spike S1: shared PostgreSQL transaction between an application table (intent) and the Wolverine durable outbox,
// plus per-message routing key over a RabbitMQ topic exchange. Disposable code: nothing here ships to production.
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Npgsql;
using RabbitMQ.Client;
using Wolverine;
using Wolverine.RDBMS;
using Wolverine.Persistence;
using Wolverine.Persistence.Durability;
using Wolverine.Postgresql;
using Wolverine.RabbitMQ;

if (args.Contains("--durability"))
{
    var t = typeof(Wolverine.DurabilitySettings);
    var inst = new Wolverine.DurabilitySettings();
    foreach (var p in t.GetProperties().OrderBy(p => p.Name)) { object? v = null; try { v = p.GetValue(inst); } catch { } Console.WriteLine($"{p.Name} ({p.PropertyType.Name}) = {v}"); }
    return;
}
if (args.Contains("--reflect3"))
{
    var t = System.Reflection.Assembly.Load("Wolverine.RabbitMQ").GetType("Wolverine.RabbitMQ.Internal.RabbitMqTransport")!;
    var tr = Activator.CreateInstance(t, true)!;
    var o = t.GetProperty("ChannelCreationOptions")!.GetValue(tr)!;
    foreach (var pr in o.GetType().GetProperties()) Console.WriteLine($"{pr.Name} = {pr.GetValue(o)}");
    return;
}
if (args.Contains("--reflect2"))
{
    var a = System.Reflection.Assembly.Load("Wolverine.RabbitMQ");
    foreach (var t in a.GetTypes().Where(t => t.Name is "RabbitMqExchange" or "RabbitMqTransport" or "RabbitMqQueue" or "RabbitMqTransportExpression" or "RabbitMqSubscriberConfiguration"))
    {
        Console.WriteLine("== " + t.FullName);
        foreach (var m in t.GetMembers(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.DeclaredOnly).Where(m => m is System.Reflection.PropertyInfo || m is System.Reflection.MethodInfo { IsSpecialName: false })) Console.Write(m.Name + ", ");
        Console.WriteLine();
    }
    return;
}
if (args.Contains("--reflect"))
{
    var asms = new[] { typeof(IMessageBus).Assembly, System.Reflection.Assembly.Load("Wolverine.Postgresql"), System.Reflection.Assembly.Load("Wolverine.RDBMS") };
    foreach (var asm in asms)
    {
        Type[] types; try { types = asm.GetTypes(); } catch (System.Reflection.ReflectionTypeLoadException e) { types = e.Types.Where(t => t != null).ToArray()!; }
        foreach (var t in types.Where(t => typeof(Wolverine.Persistence.Durability.IEnvelopeTransaction).IsAssignableFrom(t) && !t.IsInterface))
        {
            Console.WriteLine($"IMPL {asm.GetName().Name} | {t.FullName} public={t.IsPublic} ctors=" + string.Join(" ; ", t.GetConstructors(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance).Select(c => "(" + string.Join(", ", c.GetParameters().Select(p => p.ParameterType.Name)) + ")")));
        }
        foreach (var t in types.Where(t => t.IsSealed && t.IsAbstract && t.IsPublic))
            foreach (var m in t.GetMethods(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static).Where(m => m.GetParameters().Any(p => p.ParameterType.Name.Contains("Transaction") || p.ParameterType.Name.Contains("DbConnection") || p.ParameterType.Name.Contains("NpgsqlConnection"))))
                Console.WriteLine($"EXT {asm.GetName().Name} | {t.FullName}.{m.Name}({string.Join(", ", m.GetParameters().Select(p => p.ParameterType.Name + " " + p.Name))})");
    }
    return;
}

var config = new ConfigurationBuilder().AddUserSecrets(typeof(SpikeEvent).Assembly).Build();
if (args.Contains("--s1b")) { await S1b.RunAsync(config); return; }
if (args.Contains("--s4")) { var ix = Array.IndexOf(args, "--s4"); var cnt = ix + 1 < args.Length && int.TryParse(args[ix + 1], out var v) ? v : 100000; await S4.RunAsync(config, cnt, args.Contains("--tuned")); return; }
if (args.Contains("--s3")) { await S3.RunAsync(config); return; }
if (args.Contains("--s2")) { await S2.RunAsync(config); return; }
if (args.Contains("--s2raw")) { await S2.RunRawMustChangeAsync(config); return; }
var rabbitUri = config["RabbitMq:Uri"]!;
var pg = config["Postgres:ConnectionString"]!;
const string Schema = "spike_s1";
const string Exchange = "spike.events";
const string Queue = "spike-q";
const string Vhost = "test_vhost";

using var http = new HttpClient { BaseAddress = new Uri("http://localhost:15672/") };
http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.ASCII.GetBytes("tester:tester123")));

async Task<int> QueueMessages()
{
    var r = await http.GetAsync($"api/queues/{Vhost}/{Queue}");
    if (!r.IsSuccessStatusCode) return -1;
    using var doc = JsonDocument.Parse(await r.Content.ReadAsStringAsync());
    return doc.RootElement.TryGetProperty("messages", out var m) ? m.GetInt32() : 0;
}

async Task<long> Scalar(string sql)
{
    await using var c = new NpgsqlConnection(pg);
    await c.OpenAsync();
    await using var cmd = new NpgsqlCommand(sql, c);
    return Convert.ToInt64(await cmd.ExecuteScalarAsync());
}

async Task Exec(string sql)
{
    await using var c = new NpgsqlConnection(pg);
    await c.OpenAsync();
    await using var cmd = new NpgsqlCommand(sql, c);
    await cmd.ExecuteNonQueryAsync();
}

// Clean slate (idempotent).
var recover = args.Contains("--recover");
if (!recover)
{
    await Exec($"drop schema if exists {Schema} cascade; create schema {Schema};");
    await http.DeleteAsync($"api/queues/{Vhost}/{Queue}");
    await http.DeleteAsync($"api/exchanges/{Vhost}/{Exchange}");
    await Exec($"create table {Schema}.intent(event_id uuid primary key, status text not null);");
}

using var host = await Host.CreateDefaultBuilder()
    .UseWolverine(opts =>
    {
        opts.UseRabbitMq(new Uri(rabbitUri)).AutoProvision();
        opts.PersistMessagesWithPostgresql(pg, Schema + "_wolverine");
        opts.PublishMessage<SpikeEvent>()
            .ToRabbitTopics(Exchange, e => { e.ExchangeType = Wolverine.RabbitMQ.ExchangeType.Topic; e.IsDurable = true; })
            .UseDurableOutbox();
    })
    .StartAsync();

// Bind a test queue to the exchange (created by Wolverine auto-provision at startup).
await http.PutAsync($"api/queues/{Vhost}/{Queue}", new StringContent("{\"durable\":true}", Encoding.UTF8, "application/json"));
await http.PostAsync($"api/bindings/{Vhost}/e/{Exchange}/q/{Queue}", new StringContent("{\"routing_key\":\"account.#\"}", Encoding.UTF8, "application/json"));

var outgoing = $"select count(*) from {Schema}_wolverine.wolverine_outgoing_envelopes";

if (recover)
{
    var q0 = await QueueMessages();
    Console.WriteLine($"[recover] on start: outboxRows={await Scalar(outgoing)} queue={q0}");
    var sw2 = System.Diagnostics.Stopwatch.StartNew();
    while (sw2.Elapsed < TimeSpan.FromSeconds(90) && await Scalar(outgoing) > 0) await Task.Delay(1000);
    await Task.Delay(1500);
    Console.WriteLine($"[recover] after {sw2.Elapsed.TotalSeconds:F0}s: outboxRows={await Scalar(outgoing)} queue={await QueueMessages()} (delta={await QueueMessages() - q0})");
    await host.StopAsync();
    return;
}

async Task RunScenario(string name, bool commit, bool flush)
{
    var id = Guid.NewGuid();
    await Exec($"insert into {Schema}.intent values ('{id}','Pending')");
    var before = await QueueMessages();

    await using var scope = host.Services.CreateAsyncScope();
    var ctx = scope.ServiceProvider.GetRequiredService<IMessageContext>();
    await using var conn = new NpgsqlConnection(pg);
    await conn.OpenAsync();
    await using var tx = await conn.BeginTransactionAsync();

    var runtime = scope.ServiceProvider.GetRequiredService<Wolverine.Runtime.IWolverineRuntime>();
    var db = (IMessageDatabase)runtime.Storage;
    await ((Wolverine.Runtime.MessageBus)ctx).EnlistInOutboxAsync(new DatabaseEnvelopeTransaction(db, tx));
    await using (var cmd = new NpgsqlCommand($"update {Schema}.intent set status='Confirmed' where event_id='{id}'", conn, tx))
        await cmd.ExecuteNonQueryAsync();
    await ctx.BroadcastToTopicAsync("account.corp.users.created", new SpikeEvent(id));

    var outInTx = await Scalar(outgoing); // other connection: must NOT see uncommitted row
    if (commit) await tx.CommitAsync(); else await tx.RollbackAsync();
    if (commit && flush) await ((Wolverine.Runtime.MessageContext)ctx).FlushOutgoingMessagesAsync();

    var status = await Scalar($"select count(*) from {Schema}.intent where event_id='{id}' and status='Confirmed'");
    var outAfter = await Scalar(outgoing);
    var sw = System.Diagnostics.Stopwatch.StartNew();
    int after;
    do { await Task.Delay(500); after = await QueueMessages(); } while (after <= before && sw.Elapsed < TimeSpan.FromSeconds(commit ? 30 : 6));

    Console.WriteLine($"[{name}] commit={commit} flush={flush} intentConfirmed={status == 1} outboxRowsSeenOutsideTxBeforeCommit={outInTx} outboxRowsRightAfter={outAfter} queueDelta={after - before} firstSeenAfterMs={(after > before ? sw.ElapsedMilliseconds : -1)}");
}

await RunScenario("A-rollback", commit: false, flush: false);
await RunScenario("B-commit-no-flush (simulates crash before relay)", commit: true, flush: false);
await RunScenario("C-commit-flush", commit: true, flush: true);

Console.WriteLine($"outbox rows at end: {await Scalar(outgoing)}; queue messages: {await QueueMessages()}");
await host.StopAsync();

public sealed record SpikeEvent(Guid EventId);
