using Bitai.LDAPGateway.Application.Common;
using Bitai.LDAPGateway.Application.Common.Caching;
using Bitai.LDAPGateway.Application.Common.Interfaces;
using Bitai.LDAPGateway.Application.Common.Models;
using Bitai.LDAPGateway.Domain.Enums;
using Bitai.LDAPGateway.Domain.Events;
using FluentValidation;

namespace Bitai.LDAPGateway.Application.Directory.Commands.DeleteMsAdUser;

public sealed record DeleteMsAdUserCommand(
   string ServerProfile,
   CatalogType CatalogType,
   LdapIdentifierAttribute IdentifierAttribute,
   string Identifier);

public sealed class DeleteMsAdUserCommandValidator : AbstractValidator<DeleteMsAdUserCommand>
{
   public DeleteMsAdUserCommandValidator()
   {
      RuleFor(x => x.ServerProfile).NotEmpty();
      RuleFor(x => x.Identifier).NotEmpty();
   }
}

/// <summary>Handles <see cref="DeleteMsAdUserCommand"/>.</summary>
public sealed class DeleteMsAdUserCommandHandler : AccountMutationHandlerBase
{
   private readonly IDirectoryServiceConnector _directoryServiceConnector;

   public DeleteMsAdUserCommandHandler(
      IDirectoryServiceConnector directoryServiceConnector,
      IDomainEventPublisher domainEventPublisher,
      DirectoryCache cache,
      IAccountOperationJournal journal)
      : base(domainEventPublisher, cache, journal)
   {
      _directoryServiceConnector = directoryServiceConnector;
   }

   public Task<Result> Handle(DeleteMsAdUserCommand request, CancellationToken cancellationToken)
   {
      var context = new LdapRequestContext(request.ServerProfile, request.CatalogType);
      // Last known DN: only available when the request identified the account by it (no previous-state read yet).
      var lastKnownDn = request.IdentifierAttribute == LdapIdentifierAttribute.DistinguishedName ? request.Identifier : null;
      var start = new AccountOperationStart(
         "DeleteMsAdUser", request.ServerProfile, request.CatalogType, request.IdentifierAttribute, request.Identifier,
         new AccountEventDetails(DistinguishedName: lastKnownDn));

      return ExecuteAccountMutationAsync("DeleteMsAdUser", context, start,
         () => _directoryServiceConnector.DeleteMsAdUserAsync(context, request.IdentifierAttribute, request.Identifier, cancellationToken),
         (ticket, completedUtc, _) => new AccountDeletedDomainEvent(
            ticket.EventId, request.ServerProfile, request.CatalogType, request.IdentifierAttribute, request.Identifier, completedUtc, lastKnownDn),
         invalidateCache: true,
         cancellationToken);
   }
}
