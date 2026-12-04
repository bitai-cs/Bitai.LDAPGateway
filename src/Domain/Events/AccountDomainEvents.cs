using Bitai.LDAPGateway.Domain.Abstractions;
using Bitai.LDAPGateway.Domain.Enums;

namespace Bitai.LDAPGateway.Domain.Events;

/// <summary>
/// Common data of the events that report a <b>successful</b> account operation against the directory.
/// </summary>
/// <remarks>
/// An event means "the operation completed successfully", not "the account state changed because of this request".
/// <see cref="OccurredOnUtc"/> is the instant the directory call returned. Events never carry the password.
/// </remarks>
/// <param name="EventId">Identity of the operation; also the dedup key of the integration event.</param>
public abstract record AccountDomainEvent(
   Guid EventId,
   string ServerProfile,
   CatalogType CatalogType,
   LdapIdentifierAttribute IdentifierAttribute,
   string Identifier,
   DateTime OccurredOnUtc) : IDomainEvent;

/// <summary>A user account was created in the directory.</summary>
public sealed record AccountCreatedDomainEvent(
   Guid EventId,
   string ServerProfile,
   CatalogType CatalogType,
   LdapIdentifierAttribute IdentifierAttribute,
   string Identifier,
   DateTime OccurredOnUtc,
   string? SamAccountName,
   string? DistinguishedName)
   : AccountDomainEvent(EventId, ServerProfile, CatalogType, IdentifierAttribute, Identifier, OccurredOnUtc);

/// <summary>A user account was disabled in the directory (also published when it was already disabled).</summary>
public sealed record AccountDisabledDomainEvent(
   Guid EventId,
   string ServerProfile,
   CatalogType CatalogType,
   LdapIdentifierAttribute IdentifierAttribute,
   string Identifier,
   DateTime OccurredOnUtc,
   string? Reason)
   : AccountDomainEvent(EventId, ServerProfile, CatalogType, IdentifierAttribute, Identifier, OccurredOnUtc);

/// <summary>The password of a user account was changed. It never carries the password.</summary>
public sealed record AccountPasswordChangedDomainEvent(
   Guid EventId,
   string ServerProfile,
   CatalogType CatalogType,
   LdapIdentifierAttribute IdentifierAttribute,
   string Identifier,
   DateTime OccurredOnUtc,
   bool MustChangeAtNextLogon)
   : AccountDomainEvent(EventId, ServerProfile, CatalogType, IdentifierAttribute, Identifier, OccurredOnUtc);

/// <summary>A user account was deleted from the directory.</summary>
/// <param name="DistinguishedName">Last known distinguished name, when the request identified the account by it.</param>
public sealed record AccountDeletedDomainEvent(
   Guid EventId,
   string ServerProfile,
   CatalogType CatalogType,
   LdapIdentifierAttribute IdentifierAttribute,
   string Identifier,
   DateTime OccurredOnUtc,
   string? DistinguishedName)
   : AccountDomainEvent(EventId, ServerProfile, CatalogType, IdentifierAttribute, Identifier, OccurredOnUtc);
