using Wolverine.Attributes;

namespace Bitai.LDAPGateway.Infrastructure.Messaging.Events;

/// <summary>
/// Public contract of the account events published to RabbitMQ (JSON, one message per event).
/// It is independent of the domain model and of the Wolverine envelope: consumers only need these types
/// (or the JSON Schema in docs/messaging).
/// </summary>
/// <remarks>
/// <para>
/// Semantics: an event means "the operation completed successfully", not "the account state changed because of this
/// request" (a Disable on an already disabled account still publishes <c>AccountDisabled</c>). Delivery is
/// at-least-once: consumers deduplicate on <see cref="EventId"/>.
/// </para>
/// <para>
/// Versioning: additive changes keep <see cref="SchemaVersion"/>; incompatible changes increment it.
/// Consumers must ignore unknown properties. Events never carry a password. DN, sAMAccountName and Reason are sensitive.
/// </para>
/// </remarks>
public abstract record AccountIntegrationEvent
{
    public const string PublisherName = "Bitai.LDAPGateway";
    public const int CurrentSchemaVersion = 1;

    public const string OriginDirect = "Direct";
    public const string OriginReconciled = "Reconciled";

    /// <summary>Event name: <c>AccountCreated</c>, <c>AccountDisabled</c>, <c>AccountPasswordChanged</c> or <c>AccountDeleted</c>.</summary>
    public abstract string EventType { get; }

    /// <summary>Operation identity and deduplication key. A re-sent event keeps its id.</summary>
    public required Guid EventId { get; init; }

    public int SchemaVersion { get; init; } = CurrentSchemaVersion;

    /// <summary>Instant the directory call returned (not the publish time). Approximate when <see cref="Origin"/> is <c>Reconciled</c>.</summary>
    public required DateTime OccurredOnUtc { get; init; }

    /// <summary>W3C trace context of the HTTP request that caused the operation, when there was one.</summary>
    public string? TraceParent { get; init; }

    /// <summary><c>Direct</c> (published by the request that did the work) or <c>Reconciled</c> (recovered afterwards).</summary>
    public string Origin { get; init; } = OriginDirect;

    /// <summary>Only meaningful when <see cref="Origin"/> is <c>Reconciled</c>: whether the directory confirmed the outcome.</summary>
    public bool Verified { get; init; } = true;

    /// <summary>Publishing service; stable across versions and environments.</summary>
    public string Publisher { get; init; } = PublisherName;

    /// <summary>Instance identity for diagnostics only; never use it for routing or deduplication.</summary>
    public required string PublisherInstance { get; init; }

    public required string CorrelationId { get; init; }

    public required string ServerProfile { get; init; }
    public required string CatalogType { get; init; }
    public required string IdentifierAttribute { get; init; }
    public required string Identifier { get; init; }
}

[MessageIdentity("bitai.ldapgateway.account.created.v1")]
public sealed record AccountCreatedIntegrationEvent : AccountIntegrationEvent
{
    public override string EventType => "AccountCreated";
    public string? SamAccountName { get; init; }
    public string? DistinguishedName { get; init; }
}

[MessageIdentity("bitai.ldapgateway.account.disabled.v1")]
public sealed record AccountDisabledIntegrationEvent : AccountIntegrationEvent
{
    public override string EventType => "AccountDisabled";
    public string? Reason { get; init; }
}

[MessageIdentity("bitai.ldapgateway.account.password-changed.v1")]
public sealed record AccountPasswordChangedIntegrationEvent : AccountIntegrationEvent
{
    public override string EventType => "AccountPasswordChanged";
    public bool MustChangeAtNextLogon { get; init; }
}

[MessageIdentity("bitai.ldapgateway.account.deleted.v1")]
public sealed record AccountDeletedIntegrationEvent : AccountIntegrationEvent
{
    public override string EventType => "AccountDeleted";
    public string? DistinguishedName { get; init; }
}
