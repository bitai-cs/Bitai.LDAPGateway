using Bitai.LDAPGateway.Application.Common.Interfaces;
using Bitai.LDAPGateway.Domain.Events;

namespace Bitai.LDAPGateway.Infrastructure.Messaging.Reconciliation;

public enum ReconciliationAction
{
    /// <summary>The operation happened (or may have): publish its event as <c>Origin=Reconciled</c>.</summary>
    Confirm,

    /// <summary>The directory shows the operation did not happen: close without an event.</summary>
    Abandon,

    /// <summary>The directory could not answer: look again later.</summary>
    Retry
}

/// <param name="Ambiguous">The evidence is not conclusive (published anyway: a spurious notice is cheaper than a lost one).</param>
/// <param name="OccurredUtc">Best evidence of when it happened; null means "use the reconciliation time".</param>
public sealed record ReconciliationDecision(
    ReconciliationAction Action,
    bool Ambiguous,
    DateTime? OccurredUtc,
    string Reason)
{
    /// <summary>Directory-corroborated, so the event can claim <c>Verified=true</c>.</summary>
    public bool Verified => Action == ReconciliationAction.Confirm && !Ambiguous;
}

/// <summary>How far apart the directory and database clocks may be, and how much older an account may look and still be ours.</summary>
/// <param name="ClockSkew">Accounts up to this much older than the intent count as created after it (also covers the 1-second resolution of <c>whenCreated</c>).</param>
/// <param name="AmbiguousWindow">Accounts older than <paramref name="ClockSkew"/> but within this window are published as ambiguous instead of abandoned.</param>
public sealed record ReconciliationTolerances(TimeSpan ClockSkew, TimeSpan AmbiguousWindow)
{
    public static ReconciliationTolerances Default { get; } = new(TimeSpan.FromSeconds(5), TimeSpan.FromMinutes(5));
}

/// <summary>
/// Decides, from what the directory shows now and what was recorded before the call, whether an operation whose
/// outcome is unknown actually happened (plan section 3.4). Heuristic, not a causal proof: another actor producing the
/// same observable state cannot be told apart, which is why ambiguous cases are flagged.
/// </summary>
public static class ReconciliationRules
{

    /// <summary>Password changes are never verified (spike S2b): no directory read is needed.</summary>
    public static bool NeedsDirectoryCheck(string operation) => operation != AccountOperations.SetPassword;

    public static ReconciliationDecision Decide(IntentRecord intent, AccountProbeResult? probe, ReconciliationTolerances? tolerances = null)
    {
        tolerances ??= ReconciliationTolerances.Default;

        if (intent.Operation == AccountOperations.SetPassword)
        {
            // Owner decision S2b: publish unverified. A spurious "password changed" notice is cheap, a lost one is not.
            return new ReconciliationDecision(ReconciliationAction.Confirm, Ambiguous: true, null,
                "Password changes are not verified; published as reconciled and unverified.");
        }

        if (probe is null || probe.Outcome == AccountProbeOutcome.Unknown)
        {
            return new ReconciliationDecision(ReconciliationAction.Retry, false, null, "The directory could not answer.");
        }

        return intent.Operation switch
        {
            AccountOperations.Create => DecideCreate(intent, probe, tolerances),
            AccountOperations.Disable => DecideDisable(intent, probe),
            AccountOperations.Delete => DecideDelete(intent, probe),
            _ => new ReconciliationDecision(ReconciliationAction.Abandon, false, null, $"Unknown operation '{intent.Operation}'.")
        };
    }

    private static ReconciliationDecision DecideCreate(IntentRecord intent, AccountProbeResult probe, ReconciliationTolerances tolerances)
    {
        if (probe.Outcome == AccountProbeOutcome.NotFound)
        {
            return new ReconciliationDecision(ReconciliationAction.Abandon, false, null, "The account does not exist.");
        }

        if (probe.CreatedUtc is not { } created)
        {
            return new ReconciliationDecision(ReconciliationAction.Confirm, Ambiguous: true, null,
                "The account exists but its creation time could not be read.");
        }

        // The directory clock and the database clock are different clocks. Inside the skew tolerance the account is
        // taken as ours; slightly older may still be ours with a larger skew (ambiguous: published, unverified);
        // clearly older already existed, was not created by this operation, and a person must look.
        var age = intent.CreatedUtc - created;   // positive when the account is older than the intent

        if (age <= tolerances.ClockSkew)
        {
            return new ReconciliationDecision(ReconciliationAction.Confirm, false, created, "The account was created after the intent was recorded.");
        }

        return age <= tolerances.AmbiguousWindow
            ? new ReconciliationDecision(ReconciliationAction.Confirm, Ambiguous: true, created,
                "The account is slightly older than the intent; it may be ours if the directory clock runs behind.")
            : new ReconciliationDecision(ReconciliationAction.Abandon, false, null, "The account existed before the intent was recorded.");
    }

    private static ReconciliationDecision DecideDisable(IntentRecord intent, AccountProbeResult probe)
    {
        if (probe.Outcome == AccountProbeOutcome.NotFound)
        {
            return new ReconciliationDecision(ReconciliationAction.Abandon, false, null, "The account does not exist.");
        }

        if (probe.Disabled is null)
        {
            return new ReconciliationDecision(ReconciliationAction.Retry, false, null, "The account state could not be read.");
        }

        if (probe.Disabled == false)
        {
            return new ReconciliationDecision(ReconciliationAction.Abandon, false, null, "The account is still enabled.");
        }

        // Disabled now: conclusive only when it was enabled before the call.
        return intent.PreviousState?.Disabled == false
            ? new ReconciliationDecision(ReconciliationAction.Confirm, false, null, "The account was enabled before and is disabled now.")
            : new ReconciliationDecision(ReconciliationAction.Confirm, Ambiguous: true, null,
                "The account is disabled but it may already have been before the call.");
    }

    private static ReconciliationDecision DecideDelete(IntentRecord intent, AccountProbeResult probe)
    {
        if (probe.Outcome == AccountProbeOutcome.Found)
        {
            return new ReconciliationDecision(ReconciliationAction.Abandon, false, null, "The account still exists.");
        }

        return intent.PreviousState?.Exists == true
            ? new ReconciliationDecision(ReconciliationAction.Confirm, false, null, "The account existed before and is gone now.")
            : new ReconciliationDecision(ReconciliationAction.Confirm, Ambiguous: true, null,
                "The account is gone but it may not have existed before the call.");
    }

    /// <summary>Rebuilds the event of an intent from what was recorded before the call.</summary>
    public static AccountDomainEvent BuildEvent(IntentRecord i, DateTime occurredUtc) => i.Operation switch
    {
        AccountOperations.Create => new AccountCreatedDomainEvent(
            i.EventId, i.Profile, i.Catalog, i.IdentifierAttribute, i.Identifier, occurredUtc,
            i.Details.SamAccountName, i.Details.DistinguishedName),
        AccountOperations.Disable => new AccountDisabledDomainEvent(
            i.EventId, i.Profile, i.Catalog, i.IdentifierAttribute, i.Identifier, occurredUtc, i.Details.Reason),
        AccountOperations.SetPassword => new AccountPasswordChangedDomainEvent(
            i.EventId, i.Profile, i.Catalog, i.IdentifierAttribute, i.Identifier, occurredUtc, i.Details.MustChangeAtNextLogon ?? false),
        AccountOperations.Delete => new AccountDeletedDomainEvent(
            i.EventId, i.Profile, i.Catalog, i.IdentifierAttribute, i.Identifier, occurredUtc, i.Details.DistinguishedName),
        _ => throw new ArgumentOutOfRangeException(nameof(i), i.Operation, "Unknown operation.")
    };
}
