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

/// <summary>
/// Decides, from what the directory shows now and what was recorded before the call, whether an operation whose
/// outcome is unknown actually happened (plan section 3.4). Heuristic, not a causal proof: another actor producing the
/// same observable state cannot be told apart, which is why ambiguous cases are flagged.
/// </summary>
public static class ReconciliationRules
{
    /// <summary><c>whenCreated</c> has 1-second resolution and the directory clock may differ from the database clock.</summary>
    public static readonly TimeSpan CreateTolerance = TimeSpan.FromSeconds(2);

    /// <summary>Password changes are never verified (spike S2b): no directory read is needed.</summary>
    public static bool NeedsDirectoryCheck(string operation) => operation != AccountOperations.SetPassword;

    public static ReconciliationDecision Decide(IntentRecord intent, AccountProbeResult? probe)
    {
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
            AccountOperations.Create => DecideCreate(intent, probe),
            AccountOperations.Disable => DecideDisable(intent, probe),
            AccountOperations.Delete => DecideDelete(intent, probe),
            _ => new ReconciliationDecision(ReconciliationAction.Abandon, false, null, $"Unknown operation '{intent.Operation}'.")
        };
    }

    private static ReconciliationDecision DecideCreate(IntentRecord intent, AccountProbeResult probe)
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

        // An account that already existed before the intent was not created by it: no event, a person must look.
        return created >= intent.CreatedUtc - CreateTolerance
            ? new ReconciliationDecision(ReconciliationAction.Confirm, false, created, "The account was created after the intent was recorded.")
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
