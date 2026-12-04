using Bitai.LDAPGateway.Domain.Events;

namespace Bitai.LDAPGateway.Infrastructure.Messaging.Events;

/// <summary>Per-process and per-request data added to the event envelope.</summary>
public sealed record AccountEventEnvelopeContext(
    string CorrelationId,
    string? TraceParent,
    string Origin = AccountIntegrationEvent.OriginDirect,
    bool Verified = true)
{
    /// <summary>Host name and process id; diagnostics only.</summary>
    public static string PublisherInstance { get; } = $"{Environment.MachineName}:{Environment.ProcessId}";
}

/// <summary>Maps a domain event to its public integration event and routing key (explicit, no reflection).</summary>
public static class AccountIntegrationEventMapper
{
    public static (AccountIntegrationEvent Event, string RoutingKey) Map(AccountDomainEvent domainEvent, AccountEventEnvelopeContext context)
    {
        return domainEvent switch
        {
            AccountCreatedDomainEvent e => (Fill(new AccountCreatedIntegrationEvent
            {
                EventId = e.EventId,
                OccurredOnUtc = e.OccurredOnUtc,
                PublisherInstance = AccountEventEnvelopeContext.PublisherInstance,
                CorrelationId = context.CorrelationId,
                ServerProfile = e.ServerProfile,
                CatalogType = e.CatalogType.ToString(),
                IdentifierAttribute = e.IdentifierAttribute.ToString(),
                Identifier = e.Identifier,
                SamAccountName = e.SamAccountName,
                DistinguishedName = e.DistinguishedName
            }, context), AccountRoutingKey.Build(e.ServerProfile, e.CatalogType, AccountRoutingKey.Created)),

            AccountDisabledDomainEvent e => (Fill(new AccountDisabledIntegrationEvent
            {
                EventId = e.EventId,
                OccurredOnUtc = e.OccurredOnUtc,
                PublisherInstance = AccountEventEnvelopeContext.PublisherInstance,
                CorrelationId = context.CorrelationId,
                ServerProfile = e.ServerProfile,
                CatalogType = e.CatalogType.ToString(),
                IdentifierAttribute = e.IdentifierAttribute.ToString(),
                Identifier = e.Identifier,
                Reason = e.Reason
            }, context), AccountRoutingKey.Build(e.ServerProfile, e.CatalogType, AccountRoutingKey.Disabled)),

            AccountPasswordChangedDomainEvent e => (Fill(new AccountPasswordChangedIntegrationEvent
            {
                EventId = e.EventId,
                OccurredOnUtc = e.OccurredOnUtc,
                PublisherInstance = AccountEventEnvelopeContext.PublisherInstance,
                CorrelationId = context.CorrelationId,
                ServerProfile = e.ServerProfile,
                CatalogType = e.CatalogType.ToString(),
                IdentifierAttribute = e.IdentifierAttribute.ToString(),
                Identifier = e.Identifier,
                MustChangeAtNextLogon = e.MustChangeAtNextLogon
            }, context), AccountRoutingKey.Build(e.ServerProfile, e.CatalogType, AccountRoutingKey.PasswordChanged)),

            AccountDeletedDomainEvent e => (Fill(new AccountDeletedIntegrationEvent
            {
                EventId = e.EventId,
                OccurredOnUtc = e.OccurredOnUtc,
                PublisherInstance = AccountEventEnvelopeContext.PublisherInstance,
                CorrelationId = context.CorrelationId,
                ServerProfile = e.ServerProfile,
                CatalogType = e.CatalogType.ToString(),
                IdentifierAttribute = e.IdentifierAttribute.ToString(),
                Identifier = e.Identifier,
                DistinguishedName = e.DistinguishedName
            }, context), AccountRoutingKey.Build(e.ServerProfile, e.CatalogType, AccountRoutingKey.Deleted)),

            _ => throw new ArgumentOutOfRangeException(nameof(domainEvent), domainEvent.GetType().Name, "Unsupported account domain event.")
        };
    }

    private static TEvent Fill<TEvent>(TEvent integrationEvent, AccountEventEnvelopeContext context)
        where TEvent : AccountIntegrationEvent =>
        integrationEvent with { TraceParent = context.TraceParent, Origin = context.Origin, Verified = context.Verified };
}
