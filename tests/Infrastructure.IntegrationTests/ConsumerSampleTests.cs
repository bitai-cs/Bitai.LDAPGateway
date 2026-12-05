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

        var dlqArguments = new Dictionary<string, object?> { ["x-queue-type"] = "quorum" };

        await channel.QueueDeclareAsync(dlq, durable: true, exclusive: false, autoDelete: false, arguments: dlqArguments);
        await channel.QueueDeclareAsync(queue, durable: true, exclusive: false, autoDelete: false, arguments: new Dictionary<string, object?>
        {
            ["x-queue-type"] = "quorum",
            ["x-dead-letter-exchange"] = "",              // the default exchange routes by queue name
            ["x-dead-letter-routing-key"] = dlq,
            ["x-dead-letter-strategy"] = "at-least-once", // a parked event must not be lost if the DLQ cannot take it right now
            ["x-overflow"] = "reject-publish"             // required by at-least-once dead-lettering
        });
        await channel.QueueBindAsync(queue, exchange, bindingKey);

        return new ConsumerSetup { Connection = connection, Channel = channel, Queue = queue, DeadLetterQueue = dlq };
    }

    private static async Task<long> Count(NpgsqlDataSource db, string table)
    {
        await using var command = db.CreateCommand($"select count(*) from {table}");
        return (long)(await command.ExecuteScalarAsync())!;
    }

    [Theory]
    [InlineData("x; drop table users; --")]
    [InlineData("Upper")]
    [InlineData("a b")]
    [InlineData("1abc")]
    [InlineData("")]
    public void ATablePrefixThatIsNotAPlainIdentifier_IsRejected(string prefix)
    {
        Assert.ThrowsAny<ArgumentException>(() => new SampleAccountConsumer(null!, null!, "q", "c", prefix));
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

        // Wait for the duplicate to be processed AND acknowledged, not for an arbitrary time.
        await TestWait.UntilAsync(() => Task.FromResult(consumer.DuplicatesSkipped == 1 && consumer.Acknowledged == 3), Slow, "the duplicate to be skipped and acknowledged");
        Assert.Equal(2, await Count(db, consumer.EffectsTable));                        // still two: the duplicate had no effect
        Assert.Equal(0u, (await setup.Channel.QueueDeclarePassiveAsync(setup.Queue)).MessageCount);   // and it was acknowledged
        Assert.Equal(0u, (await setup.Channel.QueueDeclarePassiveAsync(setup.DeadLetterQueue)).MessageCount);
    }

    [Fact]
    public async Task TwoConsumersSharingTables_EachApplyTheSameEventOnce()
    {
        await using var service = await MessagingHarness.StartAsync(containers);
        await using var first = await DeclareAsync(service.Names.Exchange, "account.#");
        await using var second = await DeclareAsync(service.Names.Exchange, "account.#");
        await using var db = NpgsqlDataSource.Create(containers.PostgresConnectionString);
        var prefix = $"c_{Guid.NewGuid():N}"[..10];
        await using var one = new SampleAccountConsumer(db, first.Channel, first.Queue, "consumer-one", prefix);
        await using var two = new SampleAccountConsumer(db, second.Channel, second.Queue, "consumer-two", prefix);
        await one.InitializeAsync();
        await one.StartAsync();
        await two.StartAsync();

        await service.RunSuccessfulMutationAsync("EDU", "jdoe");

        await TestWait.UntilAsync(async () => await Count(db, one.EffectsTable) == 2, Slow, "both consumers to apply the event");
        Assert.Equal(0u, (await second.Channel.QueueDeclarePassiveAsync(second.DeadLetterQueue)).MessageCount);
    }

    [Theory]
    [InlineData("AccountPromoted", "Direct", true)]          // unknown event type, supported version
    [InlineData("", "Direct", true)]                         // no type
    [InlineData("AccountDisabled", "Somewhere", true)]       // origin outside the contract
    [InlineData("AccountDisabled", "Direct", "yes")]         // wrong type for verified
    public async Task AnEventThatIsNotWhatTheConsumerSupports_IsParkedNotApplied(string eventType, string origin, object verified)
    {
        await using var service = await MessagingHarness.StartAsync(containers);
        await using var setup = await DeclareAsync(service.Names.Exchange, "account.#");
        await using var db = NpgsqlDataSource.Create(containers.PostgresConnectionString);
        await using var consumer = new SampleAccountConsumer(db, setup.Channel, setup.Queue, "sample-consumer", $"c_{Guid.NewGuid():N}"[..10]);
        await consumer.InitializeAsync();
        await consumer.StartAsync();

        var body = System.Text.Json.JsonSerializer.Serialize(new Dictionary<string, object>
        {
            ["eventType"] = eventType, ["eventId"] = Guid.NewGuid(), ["schemaVersion"] = 1, ["identifier"] = "jdoe", ["origin"] = origin, ["verified"] = verified
        });
        await using var publisher = await setup.Connection.CreateChannelAsync();
        await publisher.BasicPublishAsync(service.Names.Exchange, "account.edu.lc.disabled", mandatory: false, new BasicProperties { Persistent = true }, Encoding.UTF8.GetBytes(body));

        await TestWait.UntilAsync(async () => (await setup.Channel.QueueDeclarePassiveAsync(setup.DeadLetterQueue)).MessageCount == 1, Slow, "the unsupported event to be parked");
        Assert.Equal(0, await Count(db, consumer.EffectsTable));
    }

    [Fact]
    public async Task TheDedupTable_IsPrunedByAge_AndOnlyItsOwnRecords_NotTheBusinessData()
    {
        await using var service = await MessagingHarness.StartAsync(containers);
        await using var setup = await DeclareAsync(service.Names.Exchange, "account.#");
        await using var db = NpgsqlDataSource.Create(containers.PostgresConnectionString);
        var prefix = $"c_{Guid.NewGuid():N}"[..10];
        await using var consumer = new SampleAccountConsumer(db, setup.Channel, setup.Queue, "sample-consumer", prefix);
        await using var other = new SampleAccountConsumer(db, setup.Channel, setup.Queue, "another-consumer", prefix);
        await consumer.InitializeAsync();
        await consumer.StartAsync();

        await service.RunSuccessfulMutationAsync("EDU", "old");
        await service.RunSuccessfulMutationAsync("EDU", "recent");
        await TestWait.UntilAsync(async () => await Count(db, consumer.ProcessedTable) == 2, Slow, "both events to be processed");

        // One record is from long ago; another consumer's record of the same age must survive.
        await using (var age = db.CreateCommand($"update {consumer.ProcessedTable} set processed_at = now() - interval '10 days' where event_id = (select event_id from {consumer.EffectsTable} where identifier = 'old')"))
            await age.ExecuteNonQueryAsync();
        await using (var foreign = db.CreateCommand($"insert into {consumer.ProcessedTable} (consumer, event_id, processed_at) values ('another-consumer', gen_random_uuid(), now() - interval '10 days')"))
            await foreign.ExecuteNonQueryAsync();

        Assert.Equal(1, await consumer.PurgeProcessedAsync(TimeSpan.FromDays(7)));

        Assert.Equal(2, await Count(db, consumer.ProcessedTable));   // the recent one + the other consumer's
        Assert.Equal(2, await Count(db, consumer.EffectsTable));     // business data untouched
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => consumer.PurgeProcessedAsync(TimeSpan.Zero));
    }

    private sealed class RecordingLogger : Microsoft.Extensions.Logging.ILogger
    {
        public System.Collections.Concurrent.ConcurrentQueue<(Microsoft.Extensions.Logging.LogLevel Level, string Text)> Entries { get; } = new();
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => true;
        public void Log<TState>(Microsoft.Extensions.Logging.LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Entries.Enqueue((logLevel, formatter(state, exception) + (exception is null ? "" : " [exception attached]")));
    }

    [Fact]
    public async Task ConsumerFailures_AreLoggedAndCounted_WithoutExposingTheMessageOrThePayload()
    {
        await using var service = await MessagingHarness.StartAsync(containers);
        await using var setup = await DeclareAsync(service.Names.Exchange, "account.#");
        await using var db = NpgsqlDataSource.Create(containers.PostgresConnectionString);
        var logger = new RecordingLogger();
        await using var consumer = new SampleAccountConsumer(db, setup.Channel, setup.Queue, "sample-consumer", $"c_{Guid.NewGuid():N}"[..10], logger);
        await consumer.InitializeAsync();
        consumer.Effect = (_, _, _) => throw new TimeoutException("could not reach db for user jdoe-secret");
        await consumer.StartAsync();

        await service.RunSuccessfulMutationAsync("EDU", "jdoe-secret");

        await TestWait.UntilAsync(async () => (await setup.Channel.QueueDeclarePassiveAsync(setup.DeadLetterQueue)).MessageCount == 1, Slow, "the event to be dead-lettered");

        Assert.Equal(SampleAccountConsumer.MaxAttempts, consumer.Failures);
        Assert.Equal(1, consumer.Parked);
        var lines = logger.Entries.ToArray();
        Assert.Equal(SampleAccountConsumer.MaxAttempts, lines.Length);
        Assert.Equal(Microsoft.Extensions.Logging.LogLevel.Error, lines[^1].Level);          // the last attempt is the one that parks it
        Assert.All(lines[..^1], l => Assert.Equal(Microsoft.Extensions.Logging.LogLevel.Warning, l.Level));
        Assert.All(lines, l =>
        {
            Assert.Contains("TimeoutException", l.Text);                                      // enough to diagnose
            Assert.DoesNotContain("jdoe-secret", l.Text);                                     // neither the message nor the payload
            Assert.DoesNotContain("[exception attached]", l.Text);
        });
    }

    [Fact]
    public async Task AFailureThatNeverGoesAway_IsRetriedAFewTimes_ThenDeadLettered_NotLoopedForever()
    {
        await using var service = await MessagingHarness.StartAsync(containers);
        await using var setup = await DeclareAsync(service.Names.Exchange, "account.#");
        await using var db = NpgsqlDataSource.Create(containers.PostgresConnectionString);
        await using var consumer = new SampleAccountConsumer(db, setup.Channel, setup.Queue, "sample-consumer", $"c_{Guid.NewGuid():N}"[..10]);
        await consumer.InitializeAsync();
        var attempts = 0;
        consumer.Effect = (_, _, _) => { Interlocked.Increment(ref attempts); throw new TimeoutException("database unavailable"); };
        await consumer.StartAsync();

        await service.RunSuccessfulMutationAsync("EDU", "jdoe");

        await TestWait.UntilAsync(async () => (await setup.Channel.QueueDeclarePassiveAsync(setup.DeadLetterQueue)).MessageCount == 1, Slow, "the poisoned event to be dead-lettered");
        Assert.Equal(SampleAccountConsumer.MaxAttempts, Volatile.Read(ref attempts));                     // retried, but bounded
        Assert.Equal(0, await Count(db, consumer.EffectsTable));                                         // the effect rolled back each time
        Assert.Equal(0u, (await setup.Channel.QueueDeclarePassiveAsync(setup.Queue)).MessageCount);
    }

    [Fact]
    public async Task AnEventWithABrokenPayload_IsParkedAtOnce_WithoutRetries()
    {
        await using var service = await MessagingHarness.StartAsync(containers);
        await using var setup = await DeclareAsync(service.Names.Exchange, "account.#");
        await using var db = NpgsqlDataSource.Create(containers.PostgresConnectionString);
        await using var consumer = new SampleAccountConsumer(db, setup.Channel, setup.Queue, "sample-consumer", $"c_{Guid.NewGuid():N}"[..10]);
        await consumer.InitializeAsync();
        var attempts = 0;
        consumer.Effect = (_, _, _) => { Interlocked.Increment(ref attempts); return Task.CompletedTask; };
        await consumer.StartAsync();

        // Valid id and version but the required properties are missing: retrying cannot help.
        var broken = $$"""{"eventId":"{{Guid.NewGuid()}}","schemaVersion":1}""";
        await using var publisher = await setup.Connection.CreateChannelAsync();
        await publisher.BasicPublishAsync(service.Names.Exchange, "account.edu.lc.disabled", mandatory: false, new BasicProperties { Persistent = true }, Encoding.UTF8.GetBytes(broken));

        await TestWait.UntilAsync(async () => (await setup.Channel.QueueDeclarePassiveAsync(setup.DeadLetterQueue)).MessageCount == 1, Slow, "the broken event to be parked");
        Assert.Equal(0, Volatile.Read(ref attempts));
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
