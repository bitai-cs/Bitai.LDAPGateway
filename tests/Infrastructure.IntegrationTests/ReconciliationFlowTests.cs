using Microsoft.Extensions.DependencyInjection;
using System.Text.Json;
using Bitai.LDAPGateway.Application.Common.Interfaces;
using Bitai.LDAPGateway.Infrastructure.Messaging.Reconciliation;

namespace Bitai.LDAPGateway.Infrastructure.IntegrationTests;

/// <summary>Recovery of operations whose outcome is unknown, against real PostgreSQL and RabbitMQ.</summary>
[Collection(MessagingCollection.Name)]
public sealed class ReconciliationFlowTests(ContainersFixture containers) : IAsyncLifetime
{
    private static readonly TimeSpan Slow = TimeSpan.FromSeconds(60);

    public Task InitializeAsync() => containers.EnsureBrokerRunningAsync();
    public Task DisposeAsync() => containers.EnsureBrokerRunningAsync();

    private static AccountProbeResult Found(bool? disabled = null, DateTime? created = null) => new(AccountProbeOutcome.Found, disabled, created);

    private static JsonElement Parse(string body) => JsonDocument.Parse(body).RootElement;

    // Crash between the directory call and the confirmation

    [Fact]
    public async Task ADisableThatNeverGotConfirmed_IsRecovered_AndPublishedOnceAsReconciled()
    {
        await using var service = await MessagingHarness.StartAsync(containers);
        await using var consumer = await BrokerConsumer.BindAsync(service.Names.Exchange, "account.#");

        service.Probe.Show("jdoe", Found(disabled: false));                       // before the call
        var (ticket, _) = await service.BeginAsync(identifier: "jdoe");
        service.Probe.Show("jdoe", Found(disabled: true));                        // the directory did change... then the process died
        await service.ExpireLeaseAsync(ticket.EventId);

        Assert.Equal(1, await service.Reconciler.ReconcileBatchAsync(CancellationToken.None));

        var message = Assert.Single(await consumer.DrainAsync(1, Slow));
        var body = Parse(message.Body);
        Assert.Equal("account.edu.lc.disabled", message.RoutingKey);
        Assert.Equal(ticket.EventId, body.GetProperty("eventId").GetGuid());
        Assert.Equal("Reconciled", body.GetProperty("origin").GetString());
        Assert.True(body.GetProperty("verified").GetBoolean());        // enabled before, disabled now: conclusive
        Assert.Equal("test", body.GetProperty("reason").GetString());
        Assert.Equal("Confirmed", await service.IntentStatusAsync(ticket.EventId));
        Assert.False(await service.IsAmbiguousAsync(ticket.EventId));
        Assert.Contains(service.Cache.Calls, c => c.Profile == "EDU"); // the invalidation that died with the request
        Assert.Empty(await consumer.DrainAsync(1, TimeSpan.FromSeconds(3)));
    }

    [Fact]
    public async Task TheCacheIsInvalidatedBeforeTheRecoveredEventIsCommitted()
    {
        await using var service = await MessagingHarness.StartAsync(containers);
        await using var consumer = await BrokerConsumer.BindAsync(service.Names.Exchange, "account.#");

        service.Probe.Show("jdoe", Found(disabled: false));
        var (ticket, _) = await service.BeginAsync();
        service.Probe.Show("jdoe", Found(disabled: true));
        await service.ExpireLeaseAsync(ticket.EventId);

        string? statusWhenInvalidated = null;
        long outboxWhenInvalidated = -1;
        service.Cache.OnInvalidate = async () =>
        {
            statusWhenInvalidated = await service.IntentStatusAsync(ticket.EventId);
            outboxWhenInvalidated = await service.OutboxCountAsync();
        };

        await service.Reconciler.ReconcileBatchAsync(CancellationToken.None);

        // At that moment the event was not yet in the outbox, so no consumer could have reacted to it.
        Assert.Equal("Processing", statusWhenInvalidated);
        Assert.Equal(0, outboxWhenInvalidated);
        Assert.Single(await consumer.DrainAsync(1, Slow));
    }

    [Fact]
    public async Task ThePreviousState_IsRecordedBeforeTheDirectoryCall_ForDisableAndDeleteOnly()
    {
        await using var service = await MessagingHarness.StartAsync(containers);
        service.Probe.Show("a", Found(disabled: false));
        service.Probe.Show("b", AccountProbeResult.NotFound);
        service.Probe.Show("c", Found(disabled: false));
        service.Probe.Show("d", Found(disabled: false));

        var disable = await service.BeginAsync(identifier: "a", operation: "DisableMsAdUser");
        var delete = await service.BeginAsync(identifier: "b", operation: "DeleteMsAdUser");
        var create = await service.BeginAsync(identifier: "c", operation: "CreateMsAdUser");
        var password = await service.BeginAsync(identifier: "d", operation: "SetMsAdUserPassword");

        async Task<string?> Previous(Guid id) => await service.ScalarAsync<string?>($"select previous_state::text from {service.Names.Schema}.ldap_operation_intent where event_id = '{id}'");

        Assert.Contains("\"disabled\": false", await Previous(disable.Ticket.EventId));
        Assert.Contains("\"exists\": false", await Previous(delete.Ticket.EventId));
        Assert.Null(await Previous(create.Ticket.EventId));    // create has no previous state
        Assert.Null(await Previous(password.Ticket.EventId));  // password is never verified (S2b): no extra directory read
        Assert.Equal(2, service.Probe.Calls);
    }

    [Fact]
    public async Task APreviousStateThatCannotBeRead_NeverBlocksOrFailsTheOperation()
    {
        await using var service = await MessagingHarness.StartAsync(containers, overrides: new() { ["MessageStore:Reconciler:DirectoryTimeoutSeconds"] = "1", ["MessageStore:Reconciler:Lease"] = "00:00:30" });
        service.Probe.Custom = async (_, ct) => { await Task.Delay(TimeSpan.FromMinutes(5), ct); return AccountProbeResult.Unknown; };

        var started = DateTime.UtcNow;
        var (ticket, _) = await service.BeginAsync(operation: "DisableMsAdUser");

        Assert.True(DateTime.UtcNow - started < TimeSpan.FromSeconds(10));
        Assert.Equal("Pending", await service.IntentStatusAsync(ticket.EventId));
        Assert.Null(await service.ScalarAsync<string?>($"select previous_state::text from {service.Names.Schema}.ldap_operation_intent where event_id = '{ticket.EventId}'"));
    }

    [Fact]
    public async Task ADisableOfAnAlreadyDisabledAccount_IsPublishedAsAmbiguousAndUnverified()
    {
        await using var service = await MessagingHarness.StartAsync(containers);
        await using var consumer = await BrokerConsumer.BindAsync(service.Names.Exchange, "account.#");

        service.Probe.Show("jdoe", Found(disabled: true)); // already disabled before the call
        var (ticket, _) = await service.BeginAsync();
        await service.ExpireLeaseAsync(ticket.EventId);

        await service.Reconciler.ReconcileBatchAsync(CancellationToken.None);

        var body = Parse(Assert.Single(await consumer.DrainAsync(1, Slow)).Body);
        Assert.Equal("Reconciled", body.GetProperty("origin").GetString());
        Assert.False(body.GetProperty("verified").GetBoolean());
        Assert.True(await service.IsAmbiguousAsync(ticket.EventId));
    }

    [Fact]
    public async Task ACreateWhoseAccountExistedBeforeTheIntent_IsAbandonedWithoutEvent()
    {
        await using var service = await MessagingHarness.StartAsync(containers);
        await using var consumer = await BrokerConsumer.BindAsync(service.Names.Exchange, "account.#");

        var (ticket, _) = await service.BeginAsync(operation: "CreateMsAdUser", details: new AccountEventDetails("jdoe"));
        service.Probe.Show("jdoe", Found(created: DateTime.UtcNow.AddDays(-30))); // somebody else's account
        await service.ExpireLeaseAsync(ticket.EventId);

        await service.Reconciler.ReconcileBatchAsync(CancellationToken.None);

        Assert.Equal("Abandoned", await service.IntentStatusAsync(ticket.EventId));
        Assert.Empty(await consumer.DrainAsync(1, TimeSpan.FromSeconds(4)));
        Assert.Equal(0, await service.OutboxCountAsync());
    }

    [Fact]
    public async Task ACreateThatReallyHappened_IsPublishedWithTheCreationTimeOfTheAccount()
    {
        await using var service = await MessagingHarness.StartAsync(containers);
        await using var consumer = await BrokerConsumer.BindAsync(service.Names.Exchange, "account.#");

        var (ticket, _) = await service.BeginAsync(operation: "CreateMsAdUser", details: new AccountEventDetails("jdoe", "CN=J,DC=x"));
        var created = DateTime.UtcNow.AddSeconds(1);
        service.Probe.Show("jdoe", Found(created: created));
        await service.ExpireLeaseAsync(ticket.EventId);

        await service.Reconciler.ReconcileBatchAsync(CancellationToken.None);

        var body = Parse(Assert.Single(await consumer.DrainAsync(1, Slow)).Body);
        Assert.Equal("AccountCreated", body.GetProperty("eventType").GetString());
        Assert.Equal("CN=J,DC=x", body.GetProperty("distinguishedName").GetString());
        Assert.Equal(created, body.GetProperty("occurredOnUtc").GetDateTime().ToUniversalTime(), TimeSpan.FromSeconds(1));
    }

    [Fact]
    public async Task ADeleteThatHappened_IsRecovered_ConclusivelyWhenTheAccountExistedBefore()
    {
        await using var service = await MessagingHarness.StartAsync(containers);
        await using var consumer = await BrokerConsumer.BindAsync(service.Names.Exchange, "account.#");

        service.Probe.Show("jdoe", Found(disabled: false));
        var (ticket, _) = await service.BeginAsync(operation: "DeleteMsAdUser", details: new AccountEventDetails(DistinguishedName: "CN=J,DC=x"));
        service.Probe.Show("jdoe", AccountProbeResult.NotFound);
        await service.ExpireLeaseAsync(ticket.EventId);

        await service.Reconciler.ReconcileBatchAsync(CancellationToken.None);

        var message = Assert.Single(await consumer.DrainAsync(1, Slow));
        Assert.Equal("account.edu.lc.deleted", message.RoutingKey);
        Assert.True(Parse(message.Body).GetProperty("verified").GetBoolean());
        Assert.False(await service.IsAmbiguousAsync(ticket.EventId));
    }

    [Fact]
    public async Task ADeletedPasswordIntent_IsPublishedUnverified_WithoutAnyDirectoryRead()
    {
        await using var service = await MessagingHarness.StartAsync(containers);
        await using var consumer = await BrokerConsumer.BindAsync(service.Names.Exchange, "account.#");

        var (ticket, _) = await service.BeginAsync(operation: "SetMsAdUserPassword", details: new AccountEventDetails(MustChangeAtNextLogon: true));
        await service.ExpireLeaseAsync(ticket.EventId);

        await service.Reconciler.ReconcileBatchAsync(CancellationToken.None);

        var body = Parse(Assert.Single(await consumer.DrainAsync(1, Slow)).Body);
        Assert.Equal("AccountPasswordChanged", body.GetProperty("eventType").GetString());
        Assert.Equal("Reconciled", body.GetProperty("origin").GetString());
        Assert.False(body.GetProperty("verified").GetBoolean());
        Assert.True(body.GetProperty("mustChangeAtNextLogon").GetBoolean());
        Assert.DoesNotContain("password\"", body.ToString(), StringComparison.OrdinalIgnoreCase);
        Assert.Equal(0, service.Probe.Calls);
        Assert.Empty(service.Cache.Calls); // a password change cannot alter a cached read
    }

    // Directory unreachable

    [Fact]
    public async Task WhenTheDirectoryIsUnreachable_TheIntentIsKeptAndRetriedLater_ThenRecovered()
    {
        await using var service = await MessagingHarness.StartAsync(containers);
        await using var consumer = await BrokerConsumer.BindAsync(service.Names.Exchange, "account.#");

        service.Probe.Show("jdoe", Found(disabled: false));
        var (ticket, _) = await service.BeginAsync();
        service.Probe.Show("jdoe", AccountProbeResult.Unknown);
        await service.ExpireLeaseAsync(ticket.EventId);

        await service.Reconciler.ReconcileBatchAsync(CancellationToken.None);

        // Postponed with a backoff: no event, still open, not picked again straight away.
        Assert.Equal("Processing", await service.IntentStatusAsync(ticket.EventId));
        Assert.Equal(0, await service.OutboxCountAsync());
        Assert.Equal(0, await service.Reconciler.ReconcileBatchAsync(CancellationToken.None));

        service.Probe.Show("jdoe", Found(disabled: true));
        await service.ExpireLeaseAsync(ticket.EventId);
        Assert.Equal(1, await service.Reconciler.ReconcileBatchAsync(CancellationToken.None));

        Assert.Single(await consumer.DrainAsync(1, Slow));
        Assert.Equal("Confirmed", await service.IntentStatusAsync(ticket.EventId));
        Assert.Equal(2, await service.ScalarAsync<int>($"select attempt_count from {service.Names.Schema}.ldap_operation_intent where event_id = '{ticket.EventId}'"));
    }

    // Who may be reconciled

    [Fact]
    public async Task AnOperationStillInFlight_IsNotTouched()
    {
        await using var service = await MessagingHarness.StartAsync(containers);
        var (live, _) = await service.BeginAsync(identifier: "live");   // lease still valid

        Assert.Equal(0, await service.Reconciler.ReconcileBatchAsync(CancellationToken.None));
        Assert.Equal("Pending", await service.IntentStatusAsync(live.EventId));
    }

    [Fact]
    public async Task AnExpiredLease_IsOnlyAnOrphanAfterTheOrphanAge()
    {
        await using var service = await MessagingHarness.StartAsync(containers, overrides: new() { ["MessageStore:Reconciler:OrphanAge"] = "00:02:00" });
        service.Probe.Show("jdoe", Found(disabled: true));
        var (ticket, _) = await service.BeginAsync();

        await service.ExpireLeaseAsync(ticket.EventId, TimeSpan.FromSeconds(30));
        Assert.Equal(0, await service.Reconciler.ReconcileBatchAsync(CancellationToken.None));   // 30 s < 2 min

        await service.ExpireLeaseAsync(ticket.EventId, TimeSpan.FromMinutes(3));
        Assert.Equal(1, await service.Reconciler.ReconcileBatchAsync(CancellationToken.None));
    }

    [Fact]
    public async Task ASlowHandlerThatFinishesAfterTheReconcilerAbandonedIt_StillWins_AndTheEventIsPublishedOnce()
    {
        await using var service = await MessagingHarness.StartAsync(containers);
        await using var consumer = await BrokerConsumer.BindAsync(service.Names.Exchange, "account.#");

        var (ticket, start) = await service.BeginAsync(operation: "CreateMsAdUser", details: new AccountEventDetails("jdoe"));
        service.Probe.Show("jdoe", AccountProbeResult.NotFound);                  // the directory call has not finished yet
        await service.ExpireLeaseAsync(ticket.EventId);
        await service.Reconciler.ReconcileBatchAsync(CancellationToken.None);
        Assert.Equal("Abandoned", await service.IntentStatusAsync(ticket.EventId));

        await service.CompleteAsync(ticket, start);                                 // ... and now it does: first-hand evidence

        Assert.Equal("Confirmed", await service.IntentStatusAsync(ticket.EventId));
        Assert.False(await service.IsAmbiguousAsync(ticket.EventId));

        // The event of the operation that really ran (a Create), published directly, not as a recovery.
        var message = Assert.Single(await consumer.DrainAsync(1, Slow));
        var body = Parse(message.Body);
        Assert.Equal("account.edu.lc.created", message.RoutingKey);
        Assert.Equal("bitai.ldapgateway.account.created.v1", message.Properties.Type);
        Assert.Equal("AccountCreated", body.GetProperty("eventType").GetString());
        Assert.Equal("Direct", body.GetProperty("origin").GetString());
        Assert.Equal(ticket.EventId, body.GetProperty("eventId").GetGuid());
        Assert.Empty(await consumer.DrainAsync(1, TimeSpan.FromSeconds(3)));
    }

    [Fact]
    public async Task ARequestThatConfirmsWhileTheReconcilerIsChecking_DoesNotDuplicateTheEvent()
    {
        await using var service = await MessagingHarness.StartAsync(containers);
        await using var consumer = await BrokerConsumer.BindAsync(service.Names.Exchange, "account.#");

        service.Probe.Show("jdoe", Found(disabled: false));
        var (ticket, start) = await service.BeginAsync();
        await service.ExpireLeaseAsync(ticket.EventId);

        // The reconciler is looking at the directory when the slow handler confirms.
        var released = new TaskCompletionSource();
        var entered = new TaskCompletionSource();
        service.Probe.Custom = async (_, ct) => { entered.TrySetResult(); await released.Task.WaitAsync(ct); return Found(disabled: true); };

        var cycle = service.Reconciler.ReconcileBatchAsync(CancellationToken.None);
        await entered.Task.WaitAsync(Slow);
        await service.CompleteAsync(ticket, start);
        released.SetResult();
        await cycle;

        Assert.Single(await consumer.DrainAsync(1, Slow));
        Assert.Empty(await consumer.DrainAsync(1, TimeSpan.FromSeconds(3)));
        Assert.Equal("Confirmed", await service.IntentStatusAsync(ticket.EventId));
    }

    [Fact]
    public async Task ThreeConcurrentReconcilers_ConfirmEveryOrphanExactlyOnce()
    {
        await using var service = await MessagingHarness.StartAsync(containers, overrides: new() { ["MessageStore:Reconciler:BatchSize"] = "10" });
        await using var consumer = await BrokerConsumer.BindAsync(service.Names.Exchange, "account.#");

        var ids = new List<Guid>();
        for (var i = 0; i < 30; i++)
        {
            service.Probe.Show($"u{i}", Found(disabled: true));
            var (ticket, _) = await service.BeginAsync(identifier: $"u{i}");
            await service.ExpireLeaseAsync(ticket.EventId);
            ids.Add(ticket.EventId);
        }

        // Several rounds of three racing cycles, like three gateway instances.
        for (var round = 0; round < 3; round++)
        {
            await Task.WhenAll(Enumerable.Range(0, 3).Select(_ => service.Reconciler.ReconcileBatchAsync(CancellationToken.None)));
        }

        var messages = await consumer.DrainAsync(30, Slow);
        var delivered = messages.Select(m => Parse(m.Body).GetProperty("eventId").GetGuid()).ToList();
        Assert.Equal(30, delivered.Count);
        Assert.True(ids.ToHashSet().SetEquals(delivered));
        Assert.Equal(30, delivered.Distinct().Count());                                   // no event twice
        Assert.Equal(30, await service.ScalarAsync<long>($"select count(*) from {service.Names.Schema}.ldap_operation_intent where status = 'Confirmed'"));
    }

    [Fact]
    public async Task ALongBatch_KeepsTheLeaseOfEveryIntentValidUntilItsTurn_SoNobodyElseReclaimsIt()
    {
        // 3 intents x 3 s of directory time = 9 s, longer than the 6 s lease granted when the batch is claimed.
        await using var service = await MessagingHarness.StartAsync(containers, overrides: new()
        {
            ["MessageStore:Reconciler:Lease"] = "00:00:06",
            ["MessageStore:Reconciler:DirectoryTimeoutSeconds"] = "5"
        });
        await using var consumer = await BrokerConsumer.BindAsync(service.Names.Exchange, "account.#");

        var ids = new List<Guid>();
        for (var i = 0; i < 3; i++)
        {
            var (ticket, _) = await service.BeginAsync(identifier: $"slow{i}");
            await service.ExpireLeaseAsync(ticket.EventId);
            ids.Add(ticket.EventId);
        }

        service.Probe.Custom = async (_, ct) => { await Task.Delay(TimeSpan.FromSeconds(3), ct); return Found(disabled: true); };

        var first = service.Reconciler.ReconcileBatchAsync(CancellationToken.None);
        await Task.Delay(TimeSpan.FromSeconds(7));                                   // the claim lease (6 s) is over by now
        var second = await service.Reconciler.ReconcileBatchAsync(CancellationToken.None);   // another instance polling
        await first;

        Assert.Equal(0, second);                                                      // nothing was reclaimed
        var delivered = (await consumer.DrainAsync(3, Slow)).Select(m => Parse(m.Body).GetProperty("eventId").GetGuid()).ToList();
        Assert.True(ids.ToHashSet().SetEquals(delivered));
        Assert.Equal(3, delivered.Distinct().Count());
        Assert.Equal(3, await service.ScalarAsync<long>($"select count(*) from {service.Names.Schema}.ldap_operation_intent where status = 'Confirmed' and attempt_count = 1"));
    }

    [Fact]
    public async Task TheBackgroundReconciler_RecoversAnOrphanWithoutAnyoneCallingIt()
    {
        await using var service = await MessagingHarness.StartAsync(containers, overrides: new()
        {
            ["MessageStore:Reconciler:Enabled"] = "true",
            ["MessageStore:Reconciler:PollInterval"] = "00:00:01",
            ["MessageStore:Reconciler:MaxIdleInterval"] = "00:00:02"
        });
        await using var consumer = await BrokerConsumer.BindAsync(service.Names.Exchange, "account.#");

        service.Probe.Show("jdoe", Found(disabled: false));
        var (ticket, _) = await service.BeginAsync();
        service.Probe.Show("jdoe", Found(disabled: true));
        await service.ExpireLeaseAsync(ticket.EventId);

        var message = Assert.Single(await consumer.DrainAsync(1, Slow));
        Assert.Equal(ticket.EventId, Parse(message.Body).GetProperty("eventId").GetGuid());
    }

    // Heartbeat

    [Fact]
    public async Task WhileADirectoryCallRuns_TheHeartbeatKeepsTheLeaseAlive_SoNobodyReconcilesIt()
    {
        await using var service = await MessagingHarness.StartAsync(containers, overrides: new() { ["MessageStore:IntentLease"] = "00:00:10" });
        service.Probe.Show("jdoe", Found(disabled: true));
        var (ticket, _) = await service.BeginAsync();

        await using var scope = service.Service<IServiceScopeFactory>().CreateAsyncScope();
        using (scope.ServiceProvider.GetRequiredService<IAccountOperationJournal>().StartHeartbeat(ticket))
        {
            await Task.Delay(TimeSpan.FromSeconds(16));          // longer than the 10 s lease: it would have expired
            Assert.Equal(0, await service.Reconciler.ReconcileBatchAsync(CancellationToken.None));
            Assert.True(await service.ScalarAsync<bool>($"select lease_until_utc > now() from {service.Names.Schema}.ldap_operation_intent where event_id = '{ticket.EventId}'"));
        }
    }

    // Retention

    [Fact]
    public async Task AnAbandonedIntent_IsKeptForSevenDaysAfterItWasAbandoned_NotAfterItWasCreated()
    {
        await using var service = await MessagingHarness.StartAsync(containers);
        await using var consumer = await BrokerConsumer.BindAsync(service.Names.Exchange, "account.#");

        // Created long ago, abandoned just now.
        var (ticket, start) = await service.BeginAsync(operation: "CreateMsAdUser", details: new AccountEventDetails("jdoe"));
        service.Probe.Show("jdoe", AccountProbeResult.NotFound);
        await service.ExpireLeaseAsync(ticket.EventId);
        await service.Reconciler.ReconcileBatchAsync(CancellationToken.None);
        await service.AgeAsync(ticket.EventId, TimeSpan.FromDays(30));

        Assert.Equal(0, await service.Reconciler.PurgeClosedIntentsAsync(CancellationToken.None));

        // A handler that was still running finishes: its first-hand evidence is recorded and published.
        await service.CompleteAsync(ticket, start);
        Assert.Equal("Confirmed", await service.IntentStatusAsync(ticket.EventId));
        Assert.Single(await consumer.DrainAsync(1, Slow));
    }

    [Fact]
    public async Task AnIntentThatStayedOpenLongerThanTheRetention_IsNotPurgedRightAfterItIsAbandoned()
    {
        await using var service = await MessagingHarness.StartAsync(containers);

        var (ticket, _) = await service.BeginAsync(operation: "CreateMsAdUser", details: new AccountEventDetails("jdoe"));
        service.Probe.Show("jdoe", AccountProbeResult.NotFound);
        await service.AgeAsync(ticket.EventId, TimeSpan.FromDays(30));          // open for 30 days
        await service.ExpireLeaseAsync(ticket.EventId);
        await service.ExecuteAsync($"update {service.Names.Schema}.ldap_operation_intent set last_attempt_utc = now() - interval '20 days' where event_id = '{ticket.EventId}'");

        await service.Reconciler.ReconcileBatchAsync(CancellationToken.None);   // abandons it now

        Assert.Equal("Abandoned", await service.IntentStatusAsync(ticket.EventId));
        Assert.Equal(0, await service.Reconciler.PurgeClosedIntentsAsync(CancellationToken.None));
        Assert.Equal(1, await service.IntentCountAsync());                      // kept for review
        Assert.True(await service.ScalarAsync<bool>($"select last_attempt_utc > now() - interval '1 minute' from {service.Names.Schema}.ldap_operation_intent where event_id = '{ticket.EventId}'"));
    }

    [Fact]
    public async Task TheStuckIntentsGauge_RisesWhileTheDirectoryCannotBeChecked_AndFallsBackToZeroOnceRecovered()
    {
        await using var service = await MessagingHarness.StartAsync(containers, overrides: new() { ["MessageStore:Reconciler:AlertAfterAttempts"] = "2" });

        service.Probe.Show("jdoe", Found(disabled: false));
        var (ticket, _) = await service.BeginAsync();
        service.Probe.Show("jdoe", AccountProbeResult.Unknown);                    // the directory does not answer

        for (var attempt = 0; attempt < 2; attempt++)
        {
            await service.ExpireLeaseAsync(ticket.EventId);
            await service.Reconciler.ReconcileBatchAsync(CancellationToken.None);
        }

        await service.Monitor.RefreshAsync(CancellationToken.None);
        Assert.Equal(1, service.Monitor.Snapshot.StuckIntents);

        service.Probe.Show("jdoe", Found(disabled: true));                         // it recovers
        await service.ExpireLeaseAsync(ticket.EventId);
        await service.Reconciler.ReconcileBatchAsync(CancellationToken.None);

        await service.Monitor.RefreshAsync(CancellationToken.None);
        Assert.Equal(0, service.Monitor.Snapshot.StuckIntents);                    // the alert resolves by itself
    }

    [Fact]
    public async Task AConfirmationForAnIntentThatNoLongerExists_IsNotSilent_AndDoesNotThrow()
    {
        await using var service = await MessagingHarness.StartAsync(containers);
        var (ticket, start) = await service.BeginAsync();
        await service.ExecuteAsync($"delete from {service.Names.Schema}.ldap_operation_intent where event_id = '{ticket.EventId}'");

        await service.CompleteAsync(ticket, start);   // must not fail the request

        Assert.Equal(0, await service.OutboxCountAsync());
    }

    [Fact]
    public async Task Retention_DeletesClosedIntentsAfterSevenDays_AndNeverTheOpenOnes()
    {
        await using var service = await MessagingHarness.StartAsync(containers);
        var old = TimeSpan.FromDays(8);

        var confirmedOld = await service.RunSuccessfulMutationAsync(identifier: "confirmed-old");
        var confirmedRecent = await service.RunSuccessfulMutationAsync(identifier: "confirmed-recent");
        var (failedOld, _) = await service.BeginAsync(identifier: "failed-old");
        await service.FailAsync(failedOld);
        var (pendingOld, _) = await service.BeginAsync(identifier: "pending-old");
        var (processingOld, _) = await service.BeginAsync(identifier: "processing-old");
        await service.ExecuteAsync($"update {service.Names.Schema}.ldap_operation_intent set status = 'Processing' where event_id = '{processingOld.EventId}'");

        await service.AgeAsync(confirmedOld, old);
        await service.AgeAsync(failedOld.EventId, old);
        await service.AgeAsync(pendingOld.EventId, old);
        await service.AgeAsync(processingOld.EventId, old);
        await service.AgeAsync(confirmedRecent, TimeSpan.FromDays(6));

        Assert.Equal(2, await service.Reconciler.PurgeClosedIntentsAsync(CancellationToken.None));

        Assert.Equal(3, await service.IntentCountAsync());
        Assert.Equal("Confirmed", await service.IntentStatusAsync(confirmedRecent));
        Assert.Equal("Pending", await service.IntentStatusAsync(pendingOld.EventId));
        Assert.Equal("Processing", await service.IntentStatusAsync(processingOld.EventId));
    }
}
