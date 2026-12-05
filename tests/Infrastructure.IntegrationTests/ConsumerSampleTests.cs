using System.Text;
using Bitai.LDAPGateway.Infrastructure.IntegrationTests.Samples;
using Npgsql;
using RabbitMQ.Client;

namespace Bitai.LDAPGateway.Infrastructure.IntegrationTests;

/// <summary>Runs the reference consumer of docs/messaging/consumer-guide.md against the real gateway, broker and database.</summary>
[Collection(MessagingCollection.Name)]
public sealed class ConsumerSampleTests(ContainersFixture containers) : IAsyncLifetime
{
    private static readonly TimeSpan Slow = TimeSpan.FromSeconds(60);

    public Task InitializeAsync() => containers.EnsureBrokerRunningAsync();
    public Task DisposeAsync() => containers.EnsureBrokerRunningAsync();

    private sealed class ConsumerSetup : IAsyncDisposable
    {
        public required IConnection Connection { get; init; }
        public required IChannel Channel { get; init; }
        public required string Queue { get; init; }
        public required string DeadLetterQueue { get; init; }
        public async ValueTask DisposeAsync() { await Channel.DisposeAsync(); await Connection.DisposeAsync(); }
    }

    /// <summary>What the guide asks every consumer to declare: its own durable quorum queue, bound by it, with a dead-letter queue.</summary>
    private static async Task<ConsumerSetup> DeclareAsync(string exchange, string bindingKey)
    {
        var connection = await new ConnectionFactory { HostName = "localhost", Port = ContainersFixture.BrokerPort, UserName = "tester", Password = "tester123" }.CreateConnectionAsync();
        var channel = await connection.CreateChannelAsync();
        var id = Guid.NewGuid().ToString("N")[..8];
        var queue = $"sample.{id}";
        var dlq = $"sample.{id}.dlq";

        await channel.QueueDeclareAsync(dlq, durable: true, exclusive: false, autoDelete: false, arguments: new Dictionary<string, object?> { ["x-queue-type"] = "quorum" });
        await channel.QueueDeclareAsync(queue, durable: true, exclusive: false, autoDelete: false, arguments: new Dictionary<string, object?>
        {
            ["x-queue-type"] = "quorum",
            ["x-dead-letter-exchange"] = "",              // the default exchange routes by queue name
            ["x-dead-letter-routing-key"] = dlq
        });
        await channel.QueueBindAsync(queue, exchange, bindingKey);

        return new ConsumerSetup { Connection = connection, Channel = channel, Queue = queue, DeadLetterQueue = dlq };
    }

    private static async Task<long> Count(NpgsqlDataSource db, string table)
    {
        await using var command = db.CreateCommand($"select count(*) from {table}");
        return (long)(await command.ExecuteScalarAsync())!;
    }

    [Fact]
    public async Task ADuplicateDelivery_IsAppliedOnce_AndOnlyNewEventsHaveAnEffect()
    {
        await using var service = await MessagingHarness.StartAsync(containers);
        await using var setup = await DeclareAsync(service.Names.Exchange, "account.edu.*.*");
        await using var db = NpgsqlDataSource.Create(containers.PostgresConnectionString);
        await using var consumer = new SampleAccountConsumer(db, setup.Channel, setup.Queue, "sample-consumer", $"c_{Guid.NewGuid():N}"[..10]);
        await consumer.InitializeAsync();
        await consumer.StartAsync();

        var first = await service.RunSuccessfulMutationAsync("EDU", "jdoe");
        await service.RunSuccessfulMutationAsync("EDU", "asmith");
        await service.RunSuccessfulMutationAsync("OTHER", "ignored");     // not bound: never reaches this consumer

        await TestWait.UntilAsync(async () => await Count(db, consumer.EffectsTable) == 2, Slow, "both events to be applied");

        // A broker that lost a confirm re-sends: publish the very same event again, as a re-delivery would.
        await using var republish = await setup.Connection.CreateChannelAsync();
        var body = Redelivery(first);
        await republish.BasicPublishAsync(service.Names.Exchange, "account.edu.lc.disabled", mandatory: false, new BasicProperties { Persistent = true, ContentType = "application/json" }, body);

        await Task.Delay(TimeSpan.FromSeconds(3));
        Assert.Equal(2, await Count(db, consumer.EffectsTable));                        // still two: the duplicate had no effect
        Assert.Equal(0u, (await setup.Channel.QueueDeclarePassiveAsync(setup.Queue)).MessageCount);   // and it was acknowledged
        Assert.Equal(0u, (await setup.Channel.QueueDeclarePassiveAsync(setup.DeadLetterQueue)).MessageCount);
    }

    [Fact]
    public async Task AnEventOfAnUnknownSchemaVersion_IsParkedInTheDeadLetterQueue_NotAppliedNorLost()
    {
        await using var service = await MessagingHarness.StartAsync(containers);
        await using var setup = await DeclareAsync(service.Names.Exchange, "account.#");
        await using var db = NpgsqlDataSource.Create(containers.PostgresConnectionString);
        await using var consumer = new SampleAccountConsumer(db, setup.Channel, setup.Queue, "sample-consumer", $"c_{Guid.NewGuid():N}"[..10]);
        await consumer.InitializeAsync();
        await consumer.StartAsync();

        var future = $$"""{"eventType":"AccountDisabled","eventId":"{{Guid.NewGuid()}}","schemaVersion":2,"somethingNew":true}""";
        await using var publisher = await setup.Connection.CreateChannelAsync();
        await publisher.BasicPublishAsync(service.Names.Exchange, "account.edu.lc.disabled", mandatory: false, new BasicProperties { Persistent = true }, Encoding.UTF8.GetBytes(future));

        await TestWait.UntilAsync(async () => (await setup.Channel.QueueDeclarePassiveAsync(setup.DeadLetterQueue)).MessageCount == 1, Slow, "the event to be parked");
        Assert.Equal(0, await Count(db, consumer.EffectsTable));
    }

    [Fact]
    public async Task ARecoveredEvent_ReachesTheConsumerWithItsOriginAndVerifiedFlags()
    {
        await using var service = await MessagingHarness.StartAsync(containers);
        await using var setup = await DeclareAsync(service.Names.Exchange, "account.#");
        await using var db = NpgsqlDataSource.Create(containers.PostgresConnectionString);
        await using var consumer = new SampleAccountConsumer(db, setup.Channel, setup.Queue, "sample-consumer", $"c_{Guid.NewGuid():N}"[..10]);
        await consumer.InitializeAsync();
        await consumer.StartAsync();

        var (ticket, _) = await service.BeginAsync(operation: "SetMsAdUserPassword", details: new(MustChangeAtNextLogon: false));
        await service.ExpireLeaseAsync(ticket.EventId);
        await service.Reconciler.ReconcileBatchAsync(CancellationToken.None);

        await TestWait.UntilAsync(async () => await Count(db, consumer.EffectsTable) == 1, Slow, "the recovered event to be applied");
        await using var command = db.CreateCommand($"select origin, verified from {consumer.EffectsTable}");
        await using var reader = await command.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        Assert.Equal("Reconciled", reader.GetString(0));
        Assert.False(reader.GetBoolean(1));     // a consumer that needs certainty can tell and re-read the account
    }

    /// <summary>The same event again, as a broker that lost a publisher confirm would deliver it (same <c>eventId</c>).</summary>
    private static byte[] Redelivery(Guid eventId) => Encoding.UTF8.GetBytes(
        $$"""{"eventType":"AccountDisabled","eventId":"{{eventId}}","schemaVersion":1,"occurredOnUtc":"2026-12-04T10:00:00Z","traceParent":null,"origin":"Direct","verified":true,"publisher":"Bitai.LDAPGateway","publisherInstance":"x","correlationId":"c","serverProfile":"EDU","catalogType":"LC","identifierAttribute":"SAMAccountName","identifier":"jdoe","reason":null}""");
}
