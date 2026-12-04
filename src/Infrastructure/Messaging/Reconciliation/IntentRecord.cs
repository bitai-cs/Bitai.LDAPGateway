using System.Text.Json;
using Bitai.LDAPGateway.Application.Common.Interfaces;
using Bitai.LDAPGateway.Domain.Enums;

namespace Bitai.LDAPGateway.Infrastructure.Messaging.Reconciliation;

/// <summary>State of the account recorded before a mutation. Null on an intent means it could not be read.</summary>
public sealed record AccountStateSnapshot(bool Exists, bool? Disabled)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public string ToJson() => JsonSerializer.Serialize(this, Json);

    public static AccountStateSnapshot? FromJson(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try { return JsonSerializer.Deserialize<AccountStateSnapshot>(json, Json); }
        catch (JsonException) { return null; }
    }

    public static AccountStateSnapshot? From(AccountProbeResult probe) => probe.Outcome switch
    {
        AccountProbeOutcome.Found => new AccountStateSnapshot(true, probe.Disabled),
        AccountProbeOutcome.NotFound => new AccountStateSnapshot(false, null),
        _ => null
    };
}

/// <summary>An intent row as the reconciler needs it. Never contains a password.</summary>
public sealed record IntentRecord(
    Guid EventId,
    string Operation,
    string Profile,
    CatalogType Catalog,
    LdapIdentifierAttribute IdentifierAttribute,
    string Identifier,
    AccountStateSnapshot? PreviousState,
    AccountEventDetails Details,
    DateTime CreatedUtc,
    Guid LeaseToken,
    int AttemptCount);

public static class AccountOperations
{
    public const string Create = "CreateMsAdUser";
    public const string Disable = "DisableMsAdUser";
    public const string SetPassword = "SetMsAdUserPassword";
    public const string Delete = "DeleteMsAdUser";

    /// <summary>Operations whose previous state is worth recording (create has none; password is not verified, spike S2b).</summary>
    public static bool RecordsPreviousState(string operation) => operation is Disable or Delete;
}
