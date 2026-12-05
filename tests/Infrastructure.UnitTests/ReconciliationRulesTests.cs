using Bitai.LDAPGateway.Application.Common.Interfaces;
using Bitai.LDAPGateway.Application.Common.Models;
using Moq;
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
        Assert.False(decision.Ambiguous);

        Assert.Equal(ReconciliationAction.Confirm, decision.Action);
    }

    [Theory]
    [InlineData(10)]    // directory clock 10 s behind: beyond the skew tolerance
    [InlineData(120)]
    [InlineData(299)]
    public void Create_AccountSlightlyOlderThanTheIntent_MayBeClockSkew_SoItIsPublishedAsAmbiguous_NotLost(int secondsOlder)
    {
        var decision = ReconciliationRules.Decide(Intent(AccountOperations.Create), Found(created: Created.AddSeconds(-secondsOlder)));

        Assert.Equal(ReconciliationAction.Confirm, decision.Action);
        Assert.True(decision.Ambiguous);
        Assert.False(decision.Verified);
    }

    [Fact]
    public void Create_TheTolerancesAreConfigurable()
    {
        var wide = new ReconciliationTolerances(TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(10));
        var narrow = new ReconciliationTolerances(TimeSpan.Zero, TimeSpan.Zero);
        var older = Found(created: Created.AddSeconds(-30));

        Assert.False(ReconciliationRules.Decide(Intent(AccountOperations.Create), older, wide).Ambiguous);
        Assert.Equal(ReconciliationAction.Abandon, ReconciliationRules.Decide(Intent(AccountOperations.Create), older, narrow).Action);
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
        Assert.Equal(utc, DirectoryAccountStateProbe.ToUtc(DateTime.SpecifyKind(utc, DateTimeKind.Unspecified)));
        Assert.Equal(DateTimeKind.Utc, DirectoryAccountStateProbe.ToUtc(utc.ToLocalTime()).Kind);
        Assert.Equal(utc, DirectoryAccountStateProbe.ToUtc(utc.ToLocalTime()));   // whatever zone the host runs in
    }

    [Theory]
    [InlineData(-5, "2026-12-03T20:49:41", "2026-12-04T01:49:41")]   // the offset observed on the test server
    [InlineData(2, "2026-12-04T03:49:41", "2026-12-04T01:49:41")]
    [InlineData(0, "2026-12-04T01:49:41", "2026-12-04T01:49:41")]
    public void ALocalWhenCreated_IsShiftedByTheOffsetOfItsZone_NotJustRelabelled(int offsetHours, string local, string expectedUtc)
    {
        var zone = TimeZoneInfo.CreateCustomTimeZone("test", TimeSpan.FromHours(offsetHours), "test", "test");
        var value = DateTime.SpecifyKind(DateTime.Parse(local, System.Globalization.CultureInfo.InvariantCulture), DateTimeKind.Local);

        var result = DirectoryAccountStateProbe.ToUtc(value, zone);

        Assert.Equal(DateTime.Parse(expectedUtc, System.Globalization.CultureInfo.InvariantCulture), result);
        Assert.Equal(DateTimeKind.Utc, result.Kind);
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
        var entered = new TaskCompletionSource();
        var cancelled = new TaskCompletionSource();
        var heartbeat = new LeaseHeartbeat(TimeSpan.FromMilliseconds(20), async ct =>
        {
            entered.TrySetResult();
            try { await gate.Task.WaitAsync(ct); }
            catch (OperationCanceledException) { cancelled.TrySetResult(); throw; }
        }, NullLogger.Instance, Guid.NewGuid());

        heartbeat.Start();
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));   // a renewal is really in flight (and stuck)

        var started = DateTime.UtcNow;
        heartbeat.Dispose(); // the directory call returned: a hung renewal must not delay the request

        Assert.True(DateTime.UtcNow - started < TimeSpan.FromSeconds(1));
        await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(5)); // and it is told to stop, not left running
    }
}

public sealed class DirectoryAccountStateProbeLoggingTests
{
    private sealed class CapturingLogger<T> : Microsoft.Extensions.Logging.ILogger<T>
    {
        public List<string> Lines { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => true;
        public void Log<TState>(Microsoft.Extensions.Logging.LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            => Lines.Add(formatter(state, exception) + (exception is null ? "" : " | " + exception));
    }

    private const string Identifier = "jdoe.secret.account";

    [Fact]
    public async Task AFailedDirectoryRead_NeverLogsTheAccountIdentifier()
    {
        var connector = new Moq.Mock<IDirectoryServiceConnector>();
        connector
            .Setup(c => c.GetUserAsync(It.IsAny<LdapRequestContext>(), It.IsAny<LdapIdentifierAttribute>(), It.IsAny<string>(), It.IsAny<LdapEntryAttributeSet>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Result<LdapEntryDto?>.Failure(new Error("bad_gateway", $"failed to retrieve directory user for identifier {Identifier}", 502)));
        var logger = new CapturingLogger<DirectoryAccountStateProbe>();

        var result = await new DirectoryAccountStateProbe(connector.Object, logger)
            .ProbeAsync("EDU", CatalogType.LC, LdapIdentifierAttribute.SAMAccountName, Identifier, CancellationToken.None);

        Assert.Equal(AccountProbeOutcome.Unknown, result.Outcome);
        Assert.NotEmpty(logger.Lines);
        Assert.All(logger.Lines, line => Assert.DoesNotContain(Identifier, line));
        Assert.Contains(logger.Lines, line => line.Contains("bad_gateway"));
    }

    [Fact]
    public async Task AnExceptionFromTheDirectory_NeverLogsItsMessageOrTheIdentifier()
    {
        var connector = new Moq.Mock<IDirectoryServiceConnector>();
        connector
            .Setup(c => c.GetUserAsync(It.IsAny<LdapRequestContext>(), It.IsAny<LdapIdentifierAttribute>(), It.IsAny<string>(), It.IsAny<LdapEntryAttributeSet>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException($"search for CN={Identifier},DC=x failed"));
        var logger = new CapturingLogger<DirectoryAccountStateProbe>();

        var result = await new DirectoryAccountStateProbe(connector.Object, logger)
            .ProbeAsync("EDU", CatalogType.LC, LdapIdentifierAttribute.SAMAccountName, Identifier, CancellationToken.None);

        Assert.Equal(AccountProbeOutcome.Unknown, result.Outcome);
        Assert.All(logger.Lines, line => Assert.DoesNotContain(Identifier, line));
        Assert.Contains(logger.Lines, line => line.Contains(nameof(InvalidOperationException)));
    }
}
