using Bitai.LDAPGateway.Application.Common.Interfaces;
using Bitai.LDAPGateway.Application.Common.Models;
using Bitai.LDAPGateway.Domain.Enums;
using Microsoft.Extensions.Logging;

namespace Bitai.LDAPGateway.Infrastructure.Messaging.Reconciliation;

/// <summary>Reads one account through the gateway's own directory connector (the same code path as the requests).</summary>
public sealed class DirectoryAccountStateProbe : IAccountStateProbe
{
    private const int AccountDisableFlag = 0x2;

    private readonly IDirectoryServiceConnector _connector;
    private readonly ILogger<DirectoryAccountStateProbe> _logger;

    public DirectoryAccountStateProbe(IDirectoryServiceConnector connector, ILogger<DirectoryAccountStateProbe> logger)
    {
        _connector = connector;
        _logger = logger;
    }

    public async Task<AccountProbeResult> ProbeAsync(
        string serverProfile,
        CatalogType catalogType,
        LdapIdentifierAttribute identifierAttribute,
        string identifier,
        CancellationToken cancellationToken)
    {
        try
        {
            var result = await _connector.GetUserAsync(
                new LdapRequestContext(serverProfile, catalogType),
                identifierAttribute,
                identifier,
                LdapEntryAttributeSet.All,
                cancellationToken);

            if (!result.IsSuccess)
            {
                // Only the category: the connector's messages quote the account identifier, which must not reach the logs.
                _logger.LogWarning(
                    "The directory could not be read for a reconciliation check on profile {Profile}: {ErrorCode} (status {StatusCode}).",
                    serverProfile, result.Error?.Code, result.Error?.StatusCode);
                return AccountProbeResult.Unknown;
            }

            if (result.Value is null)
            {
                return AccountProbeResult.NotFound;
            }

            return new AccountProbeResult(
                AccountProbeOutcome.Found,
                ParseDisabled(result.Value.userAccountControl),
                result.Value.whenCreated is { } created ? ToUtc(created) : null);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            // The exception type only: its message and stack may quote the identifier or the distinguished name.
            _logger.LogWarning("Reconciliation check failed on profile {Profile}: {ExceptionType}.", serverProfile, ex.GetType().Name);
            return AccountProbeResult.Unknown;
        }
    }

    /// <summary>
    /// The helper hands <c>whenCreated</c> over with the local offset of the machine (observed against the test server:
    /// <c>2026-12-03T20:49:41-05:00</c>). LDAP generalized time is UTC, so an unspecified kind is taken as UTC.
    /// </summary>
    /// <param name="localZone">The zone a <see cref="DateTimeKind.Local"/> value is expressed in; the machine's zone by default (a parameter so it can be tested under any offset).</param>
    public static DateTime ToUtc(DateTime value, TimeZoneInfo? localZone = null) => value.Kind switch
    {
        DateTimeKind.Local => TimeZoneInfo.ConvertTimeToUtc(DateTime.SpecifyKind(value, DateTimeKind.Unspecified), localZone ?? TimeZoneInfo.Local),
        DateTimeKind.Utc => value,
        _ => DateTime.SpecifyKind(value, DateTimeKind.Utc)
    };

    /// <summary>
    /// <c>userAccountControl</c> reaches the gateway either as the numeric flags or as a list of flag names, depending on
    /// the helper; both are understood. Anything else is "unknown" (null), never guessed.
    /// </summary>
    public static bool? ParseDisabled(string? userAccountControl)
    {
        if (string.IsNullOrWhiteSpace(userAccountControl)) return null;

        var text = userAccountControl.Trim();

        if (long.TryParse(text, out var flags)) return (flags & AccountDisableFlag) != 0;
        if (text.Contains("ACCOUNTDISABLE", StringComparison.OrdinalIgnoreCase)) return true;
        if (text.Contains("NORMAL_ACCOUNT", StringComparison.OrdinalIgnoreCase)) return false;

        return null;
    }
}
