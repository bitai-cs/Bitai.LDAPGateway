using Bitai.LDAPGateway.Domain.Enums;

namespace Bitai.LDAPGateway.Application.Common.Interfaces;

/// <summary>
/// Read-only look at one account in the directory. Used to record the state before a mutation and by the
/// reconciler to decide whether an operation whose outcome is unknown actually happened.
/// </summary>
public interface IAccountStateProbe
{
    /// <summary>Never throws for directory problems: they are reported as <see cref="AccountProbeOutcome.Unknown"/>.</summary>
    Task<AccountProbeResult> ProbeAsync(
        string serverProfile,
        CatalogType catalogType,
        LdapIdentifierAttribute identifierAttribute,
        string identifier,
        CancellationToken cancellationToken);
}

public enum AccountProbeOutcome
{
    /// <summary>The directory could not answer (unreachable, error, ambiguous identifier).</summary>
    Unknown,
    Found,
    NotFound
}

/// <param name="Disabled">Only meaningful when found and the directory reported it; null when it could not be read.</param>
/// <param name="CreatedUtc"><c>whenCreated</c> of the account (1-second resolution).</param>
public sealed record AccountProbeResult(AccountProbeOutcome Outcome, bool? Disabled = null, DateTime? CreatedUtc = null)
{
    public static AccountProbeResult Unknown { get; } = new(AccountProbeOutcome.Unknown);
    public static AccountProbeResult NotFound { get; } = new(AccountProbeOutcome.NotFound);
}

/// <summary>Drops the cached reads of a profile. Best effort: it never throws.</summary>
public interface IProfileCacheInvalidator
{
    Task InvalidateProfileAsync(string operationName, string serverProfile);
}
