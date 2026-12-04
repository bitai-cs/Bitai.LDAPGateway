using Bitai.LDAPGateway.Application.Common;
using Bitai.LDAPGateway.Application.Common.Caching;
using Bitai.LDAPGateway.Application.Common.Interfaces;
using Bitai.LDAPGateway.Application.Common.Models;
using Bitai.LDAPGateway.Domain.Enums;
using Bitai.LDAPGateway.Domain.Events;
using FluentValidation;

namespace Bitai.LDAPGateway.Application.Directory.Commands.DisableMsAdUser;

public sealed record DisableMsAdUserCommand(
   string ServerProfile,
   CatalogType CatalogType,
   LdapIdentifierAttribute IdentifierAttribute,
   string Identifier,
   string? Reason);

public sealed class DisableMsAdUserCommandValidator : AbstractValidator<DisableMsAdUserCommand>
{
   public DisableMsAdUserCommandValidator()
   {
      RuleFor(x => x.ServerProfile).NotEmpty();
      RuleFor(x => x.Identifier).NotEmpty();
   }
}

/// <summary>Handles <see cref="DisableMsAdUserCommand"/>.</summary>
public sealed class DisableMsAdUserCommandHandler : AccountMutationHandlerBase
{
   private readonly IDirectoryServiceConnector _directoryServiceConnector;

   public DisableMsAdUserCommandHandler(
      IDirectoryServiceConnector directoryServiceConnector,
      IDomainEventPublisher domainEventPublisher,
      DirectoryCache cache,
      IAccountOperationJournal journal)
      : base(domainEventPublisher, cache, journal)
   {
      _directoryServiceConnector = directoryServiceConnector;
   }

   public Task<Result> Handle(DisableMsAdUserCommand request, CancellationToken cancellationToken)
   {
      var context = new LdapRequestContext(request.ServerProfile, request.CatalogType);
      var start = new AccountOperationStart(
         "DisableMsAdUser", request.ServerProfile, request.CatalogType, request.IdentifierAttribute, request.Identifier,
         new AccountEventDetails(Reason: request.Reason));

      return ExecuteAccountMutationAsync("DisableMsAdUser", context, start,
         () => _directoryServiceConnector.DisableMsAdUserAsync(context, request.IdentifierAttribute, request.Identifier, request.Reason, cancellationToken),
         (ticket, completedUtc, _) => new AccountDisabledDomainEvent(
            ticket.EventId, request.ServerProfile, request.CatalogType, request.IdentifierAttribute, request.Identifier, completedUtc, request.Reason),
         invalidateCache: true,
         cancellationToken);
   }
}
