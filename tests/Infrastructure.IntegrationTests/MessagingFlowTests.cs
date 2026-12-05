using System.Text.Json;
using Bitai.LDAPGateway.Application.Common.Exceptions;
using Bitai.LDAPGateway.Application.Common.Interfaces;
using Bitai.LDAPGateway.Domain.Enums;
using Bitai.LDAPGateway.Infrastructure.Messaging.Health;
using Bitai.LDAPGateway.Infrastructure.Messaging.Intents;
using Bitai.LDAPGateway.Infrastructure.Messaging.Options;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using RabbitMQ.Client;
using Wolverine.Runtime;

namespace Bitai.LDAPGateway.Infrastructure.IntegrationTests;

/// <summary>
/// Real PostgreSQL + real RabbitMQ + real Wolverine: the flow HTTP -> intent -> directory -> confirm + outbox -> relay -> broker,
/// and the failures the feature exists to survive.
/// </summary>
[Collection(MessagingCollection.Name)]
public sealed class MessagingFlowTests(ContainersFixture containers) : IAsyncLifetime
{
    private static readonly TimeSpan Slow = TimeSpan.FromSeconds(90);

    public Task InitializeAsync() => containers.EnsureBrokerRunningAsync();
    public Task DisposeAsync() => containers.EnsureBrokerRunningAsync();

    // Happy path

    [Fact]
    public async Task ConfirmedEvent_IsDeliveredToABoundQueue_WithTheContractShape()
    {
        await using var service = await MessagingHarness.StartAsync(containers);
        await using var consumer = await BrokerConsumer.BindAsync(service.Names.Exchange, "account.edu.*.*");

        var eventId = await service.RunSuccessfulMutationAsync("EDU", "jdoe");

        var messages = await consumer.DrainAsync(1, Slow);
        var message = Assert.Single(messages);
        Assert.Equal("account.edu.lc.disabled", message.RoutingKey);
        Assert.Equal("application/json", message.Properties.ContentType);
        Assert.Equal(DeliveryModes.Persistent, message.Properties.DeliveryMode);
        Assert.Equal("bitai.ldapgateway.account.disabled.v1", message.Properties.Type); // stable, independent of CLR names

        using var json = JsonDocument.Parse(message.Body);
        var root = json.RootElement;
        Assert.Equal("AccountDisabled", root.GetProperty("eventType").GetString());
        Assert.Equal(eventId, root.GetProperty("eventId").GetGuid());
        Assert.Equal(1, root.GetProperty("schemaVersion").GetInt32());
        Assert.Equal("Bitai.LDAPGateway", root.GetProperty("publisher").GetString());
        Assert.Equal("Direct", root.GetProperty("origin").GetString());
        Assert.Equal("EDU", root.GetProperty("serverProfile").GetString());
        Assert.Equal("LC", root.GetProperty("catalogType").GetString());
        Assert.Equal("jdoe", root.GetProperty("identifier").GetString());
        Assert.Equal("test", root.GetProperty("reason").GetString());
        Assert.DoesNotContain("password", message.Body, StringComparison.OrdinalIgnoreCase);

        Assert.Equal("Confirmed", await service.IntentStatusAsync(eventId));
        await TestWait.UntilAsync(async () => await service.OutboxCountAsync() == 0, Slow, "the outbox to drain");
    }

    [Fact]
    public async Task AnEventNobodyIsBoundTo_IsRetainedInTheCatchAllQueue_NotDropped()
    {
        await using var service = await MessagingHarness.StartAsync(containers);
        await using var consumer = await BrokerConsumer.BindAsync(service.Names.Exchange, "account.other.*.*");

        await service.RunSuccessfulMutationAsync("EDU", "jdoe");

        await TestWait.UntilAsync(async () => await consumer.CountAsync(service.Names.UnroutedQueue) == 1, Slow, "the event to reach the catch-all queue");
        Assert.Equal(0u, await consumer.CountAsync());
    }

    [Fact]
    public async Task ConfirmingTwice_EnqueuesTheEventOnce()
    {
        await using var service = await MessagingHarness.StartAsync(containers);
        await using var consumer = await BrokerConsumer.BindAsync(service.Names.Exchange, "account.#");
        var (ticket, start) = await service.BeginAsync();

        await service.CompleteAsync(ticket, start);
        await service.CompleteAsync(ticket, start);

        var messages = await consumer.DrainAsync(2, TimeSpan.FromSeconds(10));
        Assert.Single(messages);
    }

    [Fact]
    public async Task AFailedOperation_PublishesNothing()
    {
        await using var service = await MessagingHarness.StartAsync(containers);
        await using var consumer = await BrokerConsumer.BindAsync(service.Names.Exchange, "account.#");
        var (ticket, _) = await service.BeginAsync();

        await service.FailAsync(ticket);

        Assert.Equal("Failed", await service.IntentStatusAsync(ticket.EventId));
        Assert.Empty(await consumer.DrainAsync(1, TimeSpan.FromSeconds(5)));
        Assert.Equal(0, await service.OutboxCountAsync());
    }

    // Atomicity

    [Fact]
    public async Task WhenTheOutboxWriteFails_TheIntentStaysPending_AndNothingIsLeftBehind()
    {
        await using var service = await MessagingHarness.StartAsync(containers);
        await using var consumer = await BrokerConsumer.BindAsync(service.Names.Exchange, "account.#");
        var w = service.Names.WolverineSchema;
        await service.ExecuteAsync($"""
            create function {w}.fail_outbox_insert() returns trigger language plpgsql as $$ begin raise exception 'simulated outbox failure'; end $$;
            create trigger fail_outbox_insert before insert on {w}.wolverine_outgoing_envelopes for each row execute function {w}.fail_outbox_insert();
            """);
        var (ticket, start) = await service.BeginAsync();

        // The directory change happened; bookkeeping failed: the request must not fail because of it.
        await service.CompleteAsync(ticket, start);

        // Intent update and outbox row are one transaction: both rolled back.
        Assert.Equal("Pending", await service.IntentStatusAsync(ticket.EventId));
        Assert.Equal(0, await service.OutboxCountAsync());
        Assert.Empty(await consumer.DrainAsync(1, TimeSpan.FromSeconds(5)));
    }

    // PostgreSQL unavailable

    [Fact]
    public async Task WhenPostgresIsUnreachable_TheIntentIsRejectedQuickly_BeforeTheDirectoryWouldBeCalled()
    {
        await using var service = await MessagingHarness.StartAsync(containers);
        var unreachable = NpgsqlDataSource.Create("Host=127.0.0.1;Port=1;Username=x;Password=x;Database=x;Timeout=2");
        var options = Microsoft.Extensions.Options.Options.Create(new MessageStoreOptions { ConnectionString = "x", Schema = service.Names.Schema, WolverineSchema = service.Names.WolverineSchema });
        var journal = new PostgresAccountOperationJournal(unreachable, new IntentConfirmer(unreachable, service.Service<IWolverineRuntime>()), service.Probe, service.Service<IOutboxCircuitBreaker>(), options, NullLogger<PostgresAccountOperationJournal>.Instance);

        var started = DateTime.UtcNow;
        var exception = await Assert.ThrowsAsync<MessagingUnavailableException>(() => journal.BeginAsync(
            new AccountOperationStart("DeleteMsAdUser", "EDU", CatalogType.LC, LdapIdentifierAttribute.SAMAccountName, "jdoe", new AccountEventDetails()),
            CancellationToken.None));

        Assert.True(DateTime.UtcNow - started < TimeSpan.FromSeconds(15));
        Assert.NotNull(exception.RetryAfter);
        Assert.NotNull(exception.InnerException);
    }

    // Production topology: declared by infrastructure as code, the gateway user may only publish.

    [Fact]
    public async Task APublishOnlyBrokerUser_WorksWithTheTopologyDeclaredOutsideTheGateway()
    {
        var names = HarnessNames.New();
        const string user = "gateway-publisher";
        const string password = "gw-pass-1";

        // What the IaC does: user with write permission on the exchange only, and the topology (see docs/messaging).
        Assert.Equal(0, (await containers.Broker.ExecAsync(["rabbitmqctl", "add_user", user, password])).ExitCode);
        Assert.Equal(0, (await containers.Broker.ExecAsync(["rabbitmqctl", "set_permissions", "-p", "/", user, "^$", $"^{System.Text.RegularExpressions.Regex.Escape(names.Exchange)}$", "^$"])).ExitCode);
        await using var admin = await BrokerConsumer.DeclareTopologyAsync(names.Exchange, names.UnroutedQueue, "account.edu.*.*");

        var overrides = new Dictionary<string, string?>
        {
            ["RabbitMq:UserName"] = user,
            ["RabbitMq:Password"] = password,
            ["RabbitMq:AutoProvision"] = "false"
        };
        await using var service = await MessagingHarness.StartAsync(containers, names, overrides);

        var eventId = await service.RunSuccessfulMutationAsync("EDU", "jdoe");

        var messages = await Receive(admin, 1);
        Assert.Contains(messages, m => m.Body.Contains(eventId.ToString(), StringComparison.OrdinalIgnoreCase));
        await TestWait.UntilAsync(async () => await service.OutboxCountAsync() == 0, Slow, "the outbox to drain");
    }

    // Broker outage

    [Fact]
    public async Task WhenTheBrokerIsDown_TheEventIsKeptInPostgres_AndDeliveredAfterItReturns()
    {
        await using var service = await MessagingHarness.StartAsync(containers);
        await using var consumer = await BrokerConsumer.BindAsync(service.Names.Exchange, "account.#");

        await containers.Broker.StopAsync();
        var eventId = await service.RunSuccessfulMutationAsync();

        // The mutation completed and the event is durable although the broker is unreachable.
        Assert.Equal("Confirmed", await service.IntentStatusAsync(eventId));
        Assert.True(await service.OutboxCountAsync() >= 1);

        await containers.EnsureBrokerRunningAsync();

        await TestWait.UntilAsync(async () => await service.OutboxCountAsync() == 0, Slow, "the outbox to drain after the broker returned");
        var messages = await Receive(consumer, 1);
        Assert.Contains(messages, m => m.Body.Contains(eventId.ToString(), StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task AServiceRestartWithPendingOutboxMessages_DeliversThemWhenItIsBackUp()
    {
        var names = HarnessNames.New();
        Guid eventId;
        await using (var first = await MessagingHarness.StartAsync(containers, names))
        {
            await using var binder = await BrokerConsumer.BindAsync(names.Exchange, "account.#");
            await containers.Broker.StopAsync();
            eventId = await first.RunSuccessfulMutationAsync();
            Assert.True(await first.OutboxCountAsync() >= 1);
            await first.StopHostAsync(); // the service goes away with the event still only in PostgreSQL
        }

        await containers.EnsureBrokerRunningAsync();
        await using var second = await MessagingHarness.StartAsync(containers, names);
        await using var consumer = await BrokerConsumer.BindAsync(names.Exchange, "account.#");

        // The new instance recovers the persisted message and relays it.
        var messages = await Receive(consumer, 1);
        Assert.Contains(messages, m => m.Body.Contains(eventId.ToString(), StringComparison.OrdinalIgnoreCase));
        await TestWait.UntilAsync(async () => await second.OutboxCountAsync() == 0, Slow, "the outbox to drain");
    }

    [Fact]
    public async Task TwoInstancesSharingTheStore_DeliverEveryEvent()
    {
        var names = HarnessNames.New();
        await using var one = await MessagingHarness.StartAsync(containers, names);
        await using var two = await MessagingHarness.StartAsync(containers, names);
        await using var consumer = await BrokerConsumer.BindAsync(names.Exchange, "account.#");

        var ids = new List<Guid>();
        for (var i = 0; i < 20; i++)
        {
            ids.Add(await one.RunSuccessfulMutationAsync("EDU", $"u1-{i}"));
            ids.Add(await two.RunSuccessfulMutationAsync("EDU", $"u2-{i}"));
        }

        // At-least-once: duplicates are allowed, losses are not.
        var messages = await Receive(consumer, ids.Count);
        var delivered = messages.Select(m => JsonDocument.Parse(m.Body).RootElement.GetProperty("eventId").GetGuid()).ToHashSet();
        Assert.True(ids.ToHashSet().SetEquals(delivered));
        Assert.Equal(ids.Count, await one.ScalarAsync<long>($"select count(*) from {names.Schema}.ldap_operation_intent where status = 'Confirmed'"));
    }

    // Circuit breaker

    [Fact]
    public async Task WhenTheBacklogIsOverTheLimit_MutationsAreRejectedBeforeTheIntent_AndRecoverAfterDrain()
    {
        var overrides = new Dictionary<string, string?> { ["MessageStore:CircuitBreaker:MaxRows"] = "3" };
        await using var service = await MessagingHarness.StartAsync(containers, overrides: overrides);
        await using var consumer = await BrokerConsumer.BindAsync(service.Names.Exchange, "account.#");

        await containers.Broker.StopAsync();
        for (var i = 0; i < 4; i++) await service.RunSuccessfulMutationAsync("EDU", $"u{i}");
        await service.Monitor.RefreshAsync(CancellationToken.None);

        Assert.True(service.Monitor.Snapshot.CircuitBreakerOpen);
        var intentsBefore = await service.IntentCountAsync();
        await Assert.ThrowsAsync<MessagingUnavailableException>(() => service.BeginAsync());
        Assert.Equal(intentsBefore, await service.IntentCountAsync()); // rejected before the insert

        await containers.EnsureBrokerRunningAsync();
        await TestWait.UntilAsync(async () => await service.OutboxCountAsync() == 0, Slow, "the backlog to drain");
        await service.Monitor.RefreshAsync(CancellationToken.None);

        Assert.False(service.Monitor.Snapshot.CircuitBreakerOpen);
        await service.BeginAsync(); // accepted again
    }

    [Fact]
    public async Task TheBacklogMonitor_MeasuresTheOutbox_IncludingTheDerivedOldestAge()
    {
        await using var service = await MessagingHarness.StartAsync(containers);
        await containers.Broker.StopAsync();
        await service.RunSuccessfulMutationAsync();
        await Task.Delay(1500);

        await service.Monitor.RefreshAsync(CancellationToken.None);
        var snapshot = service.Monitor.Snapshot;

        Assert.True(snapshot.Rows >= 1);
        Assert.True(snapshot.SizeBytes > 0);
        // Regression guard for the derivation from the Wolverine envelope id: a Wolverine upgrade that changes the
        // id format makes the age unknown (null) and fails here.
        Assert.NotNull(snapshot.OldestAge);
        Assert.InRange(snapshot.OldestAge!.Value, TimeSpan.FromSeconds(1), TimeSpan.FromMinutes(5));
        Assert.Null(snapshot.MeasurementError);
    }

    private static async Task<List<BrokerConsumer.Received>> Receive(BrokerConsumer consumer, int atLeast)
    {
        var messages = await consumer.DrainAsync(atLeast, Slow);
        Assert.True(messages.Count >= atLeast, $"Expected at least {atLeast} message(s) but received {messages.Count}.");
        return messages;
    }
}
