using Bitai.LDAPGateway.Application.Common;
using Bitai.LDAPGateway.Application.Common.Caching;
using Bitai.LDAPGateway.Application.Common.Interfaces;
using Bitai.LDAPGateway.Application.Common.Models;
using Bitai.LDAPGateway.Domain.Enums;
using Bitai.LDAPGateway.Domain.Events;
using FluentValidation;

namespace Bitai.LDAPGateway.Application.Directory.Commands.SetMsAdUserPassword;

public sealed record SetMsAdUserPasswordCommand(
   string ServerProfile,
   CatalogType CatalogType,
   LdapIdentifierAttribute IdentifierAttribute,
   string Identifier,
   string NewPassword,
   bool MustChangeAtNextLogon)
{
   // Wolverine logs the message (ToString) when a handler fails: never print the password.
   private bool PrintMembers(System.Text.StringBuilder builder)
   {
      builder.Append($"ServerProfile = {ServerProfile}, CatalogType = {CatalogType}, IdentifierAttribute = {IdentifierAttribute}, Identifier = {Identifier}, NewPassword = ***, MustChangeAtNextLogon = {MustChangeAtNextLogon}");
      return true;
   }
};

public sealed class SetMsAdUserPasswordCommandValidator : AbstractValidator<SetMsAdUserPasswordCommand>
{
   public SetMsAdUserPasswordCommandValidator()
   {
      RuleFor(x => x.ServerProfile).NotEmpty();
      RuleFor(x => x.Identifier).NotEmpty();
      RuleFor(x => x.NewPassword).NotEmpty();
   }
}

/// <summary>Handles <see cref="SetMsAdUserPasswordCommand"/>.</summary>
public sealed class SetMsAdUserPasswordCommandHandler : AccountMutationHandlerBase
{
   private readonly IDirectoryServiceConnector _directoryServiceConnector;

   public SetMsAdUserPasswordCommandHandler(
      IDirectoryServiceConnector directoryServiceConnector,
      IDomainEventPublisher domainEventPublisher,
      DirectoryCache cache,
      IAccountOperationJournal journal)
      : base(domainEventPublisher, cache, journal)
   {
      _directoryServiceConnector = directoryServiceConnector;
   }

   public Task<Result> Handle(SetMsAdUserPasswordCommand request, CancellationToken cancellationToken)
   {
      var context = new LdapRequestContext(request.ServerProfile, request.CatalogType);
      // The journal and the event never receive the password (only the MustChangeAtNextLogon flag).
      var start = new AccountOperationStart(
         "SetMsAdUserPassword", request.ServerProfile, request.CatalogType, request.IdentifierAttribute, request.Identifier,
         new AccountEventDetails(MustChangeAtNextLogon: request.MustChangeAtNextLogon));

      // No cache invalidation: the password is never returned by any cached read, so no entry can become stale.
      return ExecuteAccountMutationAsync("SetMsAdUserPassword", context, start,
         () => _directoryServiceConnector.SetMsAdUserPasswordAsync(context, request.IdentifierAttribute, request.Identifier, request.NewPassword, request.MustChangeAtNextLogon, cancellationToken),
         (ticket, completedUtc, _) => new AccountPasswordChangedDomainEvent(
            ticket.EventId, request.ServerProfile, request.CatalogType, request.IdentifierAttribute, request.Identifier, completedUtc, request.MustChangeAtNextLogon),
         invalidateCache: false,
         cancellationToken);
   }
}
