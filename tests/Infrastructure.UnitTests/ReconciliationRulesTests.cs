using Bitai.LDAPGateway.Application.Common.Interfaces;
using Bitai.LDAPGateway.Domain.Enums;
using Bitai.LDAPGateway.Domain.Events;
using Bitai.LDAPGateway.Infrastructure.Messaging.Intents;
using Bitai.LDAPGateway.Infrastructure.Messaging.Reconciliation;
using Microsoft.Extensions.Logging.Abstractions;

namespace Bitai.LDAPGateway.Infrastructure.UnitTests;

public sealed class ReconciliationRulesTests
{
    private static readonly DateTime Created = new(2026, 12, 4, 10, 0, 0, DateTimeKind.Utc);

    private static IntentRecord Intent(string operation, AccountStateSnapshot? previous = null, AccountEventDetails? details = null) =>
        new(Guid.NewGuid(), operation, "EDU", CatalogType.LC, LdapIdentifierAttribute.SAMAccountName, "jdoe",
            previous, details ?? new AccountEventDetails(), Created, Guid.NewGuid(), 1);

    private static AccountProbeResult Found(bool? disabled = null, DateTime? created = null) => new(AccountProbeOutcome.Found, disabled, created);

    // Create

    [Fact]
    public void Create_AccountCreatedAfterTheIntent_IsConfirmedWithItsCreationTime()
    {
        var when = Created.AddSeconds(3);
        var decision = ReconciliationRules.Decide(Intent(AccountOperations.Create), Found(created: when));

        Assert.Equal(ReconciliationAction.Confirm, decision.Action);
        Assert.False(decision.Ambiguous);
        Assert.True(decision.Verified);
        Assert.Equal(when, decision.OccurredUtc);
    }

    [Fact]
    public void Create_CreationTimeIsTruncatedToTheSecond_SoTheToleranceAcceptsIt()
    {
        var decision = ReconciliationRules.Decide(Intent(AccountOperations.Create), Found(created: Created.AddSeconds(-1.5)));

        Assert.Equal(ReconciliationAction.Confirm, decision.Action);
    }

    [Fact]
    public void Create_AccountOlderThanTheIntent_IsAbandonedWithoutEvent()
    {
        var decision = ReconciliationRules.Decide(Intent(AccountOperations.Create), Found(created: Created.AddMinutes(-30)));

        Assert.Equal(ReconciliationAction.Abandon, decision.Action);
    }

    [Fact]
    public void Create_AccountMissing_IsAbandoned()
    {
        Assert.Equal(ReconciliationAction.Abandon, ReconciliationRules.Decide(Intent(AccountOperations.Create), AccountProbeResult.NotFound).Action);
    }

    [Fact]
    public void Create_WithoutACreationTime_IsPublishedAsAmbiguous()
    {
        var decision = ReconciliationRules.Decide(Intent(AccountOperations.Create), Found(created: null));

        Assert.Equal(ReconciliationAction.Confirm, decision.Action);
        Assert.True(decision.Ambiguous);
        Assert.False(decision.Verified);
        Assert.Null(decision.OccurredUtc);
    }

    // Disable

    [Fact]
    public void Disable_EnabledBeforeAndDisabledNow_IsConfirmedConclusively()
    {
        var decision = ReconciliationRules.Decide(Intent(AccountOperations.Disable, new AccountStateSnapshot(true, false)), Found(disabled: true));

        Assert.Equal(ReconciliationAction.Confirm, decision.Action);
        Assert.False(decision.Ambiguous);
    }

    [Theory]
    [InlineData(true)]   // it was already disabled: the same request would leave the same state
    [InlineData(null)]   // no previous state was recorded
    public void Disable_DisabledNowButNotProvenToBeOurs_IsPublishedAsAmbiguous(bool? previouslyDisabled)
    {
        AccountStateSnapshot? previous = previouslyDisabled is null ? null : new AccountStateSnapshot(true, previouslyDisabled);

        var decision = ReconciliationRules.Decide(Intent(AccountOperations.Disable, previous), Found(disabled: true));

        Assert.Equal(ReconciliationAction.Confirm, decision.Action);
        Assert.True(decision.Ambiguous);
        Assert.False(decision.Verified);
    }

    [Fact]
    public void Disable_StillEnabled_IsAbandoned()
    {
        Assert.Equal(ReconciliationAction.Abandon,
            ReconciliationRules.Decide(Intent(AccountOperations.Disable, new AccountStateSnapshot(true, false)), Found(disabled: false)).Action);
    }

    [Fact]
    public void Disable_StateUnreadable_IsRetried()
    {
        Assert.Equal(ReconciliationAction.Retry, ReconciliationRules.Decide(Intent(AccountOperations.Disable), Found(disabled: null)).Action);
    }

    // Delete

    [Fact]
    public void Delete_ExistedBeforeAndGoneNow_IsConfirmedConclusively()
    {
        var decision = ReconciliationRules.Decide(Intent(AccountOperations.Delete, new AccountStateSnapshot(true, false)), AccountProbeResult.NotFound);

        Assert.Equal(ReconciliationAction.Confirm, decision.Action);
        Assert.False(decision.Ambiguous);
    }

    [Fact]
    public void Delete_GoneButPriorExistenceUnknown_IsPublishedAsAmbiguous()
    {
        var decision = ReconciliationRules.Decide(Intent(AccountOperations.Delete), AccountProbeResult.NotFound);

        Assert.Equal(ReconciliationAction.Confirm, decision.Action);
        Assert.True(decision.Ambiguous);
    }

    [Fact]
    public void Delete_AccountStillThere_IsAbandoned()
    {
        Assert.Equal(ReconciliationAction.Abandon,
            ReconciliationRules.Decide(Intent(AccountOperations.Delete, new AccountStateSnapshot(true, false)), Found()).Action);
    }

    // Password: never verified (owner decision, spike S2b)

    [Fact]
    public void Password_IsAlwaysPublishedUnverified_WithoutReadingTheDirectory()
    {
        Assert.False(ReconciliationRules.NeedsDirectoryCheck(AccountOperations.SetPassword));

        var decision = ReconciliationRules.Decide(Intent(AccountOperations.SetPassword), probe: null);

        Assert.Equal(ReconciliationAction.Confirm, decision.Action);
        Assert.True(decision.Ambiguous);
        Assert.False(decision.Verified);
    }

    // Directory unreachable

    [Theory]
    [InlineData(AccountOperations.Create)]
    [InlineData(AccountOperations.Disable)]
    [InlineData(AccountOperations.Delete)]
    public void WhenTheDirectoryCannotAnswer_TheCheckIsRetried(string operation)
    {
        Assert.Equal(ReconciliationAction.Retry, ReconciliationRules.Decide(Intent(operation), AccountProbeResult.Unknown).Action);
        Assert.Equal(ReconciliationAction.Retry, ReconciliationRules.Decide(Intent(operation), probe: null).Action);
    }

    // Event rebuilt from what was recorded

    [Fact]
    public void TheEventIsRebuiltFromTheIntent_WithItsOwnEventId()
    {
        var disabled = Intent(AccountOperations.Disable, details: new AccountEventDetails(Reason: "left"));
        var password = Intent(AccountOperations.SetPassword, details: new AccountEventDetails(MustChangeAtNextLogon: true));
        var deleted = Intent(AccountOperations.Delete, details: new AccountEventDetails(DistinguishedName: "CN=J,DC=x"));
        var created = Intent(AccountOperations.Create, details: new AccountEventDetails("jdoe", "CN=J,DC=x"));
        var at = Created.AddMinutes(1);

        Assert.Equal("left", Assert.IsType<AccountDisabledDomainEvent>(ReconciliationRules.BuildEvent(disabled, at)).Reason);
        Assert.True(Assert.IsType<AccountPasswordChangedDomainEvent>(ReconciliationRules.BuildEvent(password, at)).MustChangeAtNextLogon);
        Assert.Equal("CN=J,DC=x", Assert.IsType<AccountDeletedDomainEvent>(ReconciliationRules.BuildEvent(deleted, at)).DistinguishedName);
        var c = Assert.IsType<AccountCreatedDomainEvent>(ReconciliationRules.BuildEvent(created, at));
        Assert.Equal(("jdoe", "CN=J,DC=x"), (c.SamAccountName, c.DistinguishedName));
        Assert.All(new[] { disabled, password, deleted, created }, i => Assert.Equal(i.EventId, ReconciliationRules.BuildEvent(i, at).EventId));
        Assert.All(new[] { disabled, password, deleted, created }, i => Assert.Equal(at, ReconciliationRules.BuildEvent(i, at).OccurredOnUtc));
    }

    // Snapshot and probe parsing

    [Fact]
    public void TheSnapshot_RoundTripsThroughJson_AndBadJsonIsIgnored()
    {
        var json = new AccountStateSnapshot(true, false).ToJson();

        Assert.Equal(new AccountStateSnapshot(true, false), AccountStateSnapshot.FromJson(json));
        Assert.Null(AccountStateSnapshot.FromJson(null));
        Assert.Null(AccountStateSnapshot.FromJson("{not json"));
        Assert.Null(AccountStateSnapshot.From(AccountProbeResult.Unknown));
        Assert.Equal(new AccountStateSnapshot(false, null), AccountStateSnapshot.From(AccountProbeResult.NotFound));
    }

    [Theory]
    [InlineData("514", true)]
    [InlineData("512", false)]
    [InlineData("66050", true)]
    [InlineData("NORMAL_ACCOUNT, ACCOUNTDISABLE", true)]
    [InlineData("NORMAL_ACCOUNT,DONT_EXPIRE_PASSWORD", false)]
    [InlineData("", null)]
    [InlineData(null, null)]
    [InlineData("something else", null)]
    public void UserAccountControl_IsUnderstoodAsNumberOrFlagNames_AndNeverGuessed(string? value, bool? expected)
    {
        Assert.Equal(expected, DirectoryAccountStateProbe.ParseDisabled(value));
    }

    [Fact]
    public void WhenCreated_IsConvertedToUtcWhateverKindTheHelperReturns()
    {
        var utc = new DateTime(2026, 12, 4, 1, 49, 41, DateTimeKind.Utc);

        Assert.Equal(utc, DirectoryAccountStateProbe.ToUtc(utc));
        Assert.Equal(utc, DirectoryAccountStateProbe.ToUtc(utc.ToLocalTime()));
        Assert.Equal(utc, DirectoryAccountStateProbe.ToUtc(DateTime.SpecifyKind(utc, DateTimeKind.Unspecified)));
        Assert.Equal(DateTimeKind.Utc, DirectoryAccountStateProbe.ToUtc(utc.ToLocalTime()).Kind);
    }

    // Heartbeat: best effort, never throws, stops with the call

    [Fact]
    public async Task Heartbeat_KeepsRenewing_AndSurvivesRenewalsThatThrow()
    {
        var attempts = 0;
        using var heartbeat = new LeaseHeartbeat(TimeSpan.FromMilliseconds(30), _ =>
        {
            Interlocked.Increment(ref attempts);
            throw new InvalidOperationException("PostgreSQL is slow");
        }, NullLogger.Instance, Guid.NewGuid());

        heartbeat.Start();
        await Task.Delay(400);

        Assert.True(attempts >= 3, $"It should keep trying after failures (attempts: {attempts}).");
    }

    [Fact]
    public async Task Heartbeat_StopsWhenDisposed()
    {
        var attempts = 0;
        var heartbeat = new LeaseHeartbeat(TimeSpan.FromMilliseconds(30), _ => { Interlocked.Increment(ref attempts); return Task.CompletedTask; }, NullLogger.Instance, Guid.NewGuid());

        heartbeat.Start();
        await Task.Delay(200);
        heartbeat.Dispose();
        await Task.Delay(100);
        var after = attempts;
        await Task.Delay(300);

        Assert.True(after >= 1);
        Assert.Equal(after, attempts);
        heartbeat.Dispose(); // idempotent
    }

    [Fact]
    public async Task Heartbeat_DoesNotBlockTheCaller_WhenARenewalHangs()
    {
        var gate = new TaskCompletionSource();
        var heartbeat = new LeaseHeartbeat(TimeSpan.FromMilliseconds(20), async ct => await gate.Task.WaitAsync(ct), NullLogger.Instance, Guid.NewGuid());

        heartbeat.Start();
        await Task.Delay(100);

        var started = DateTime.UtcNow;
        heartbeat.Dispose(); // the directory call returned: a hung renewal must not delay the request
        Assert.True(DateTime.UtcNow - started < TimeSpan.FromSeconds(1));
    }
}
