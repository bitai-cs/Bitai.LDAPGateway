using Bitai.LDAPGateway.Application.Common;
using Bitai.LDAPGateway.Application.Common.Caching;
using Bitai.LDAPGateway.Application.Common.Interfaces;
using Bitai.LDAPGateway.Application.Common.Models;
using Bitai.LDAPGateway.Domain.Enums;
using Bitai.LDAPGateway.Domain.Events;
using FluentValidation;

namespace Bitai.LDAPGateway.Application.Directory.Commands.CreateMsAdUser;

public sealed record CreateMsAdUserCommand(
   string ServerProfile,
   CatalogType CatalogType) : CreateMsAdUserDto
{
   // Wolverine logs the message (ToString) when a handler fails: never print the password inherited from the DTO.
   protected override bool PrintMembers(System.Text.StringBuilder builder)
   {
      builder.Append($"ServerProfile = {ServerProfile}, CatalogType = {CatalogType}, DistinguishedName = {DistinguishedName}, SAMAccountName = {SAMAccountName}, Password = ***");
      return true;
   }
};

public sealed class CreateMsAdUserCommandValidator : AbstractValidator<CreateMsAdUserCommand>
{
    public CreateMsAdUserCommandValidator()
    {
        RuleFor(x => x.ServerProfile).NotEmpty();
        RuleFor(x => x.CatalogType).NotEqual(CatalogType.GC).WithMessage("Cannot create user accounts in the global catalog of the LDAP server.");

        RuleFor(x => x.DistinguishedName).NotEmpty();
        RuleFor(x => x.DistinguishedNameOfContainer).NotEmpty();
        RuleFor(x => x.Cn).NotEmpty();
        RuleFor(x => x.DisplayName).NotEmpty();
        RuleFor(x => x.SAMAccountName).NotEmpty();
        RuleFor(x => x.ObjectClass).NotEmpty();
    }
}

/// <summary>Handles <see cref="CreateMsAdUserCommand"/>.</summary>
public sealed class CreateMsAdUserCommandHandler : AccountMutationHandlerBase
{
    private readonly IDirectoryServiceConnector _directoryServiceConnector;

    public CreateMsAdUserCommandHandler(
       IDirectoryServiceConnector directoryServiceConnector,
       IDomainEventPublisher domainEventPublisher,
       DirectoryCache cache,
       IAccountOperationJournal journal)
       : base(domainEventPublisher, cache, journal)
    {
        _directoryServiceConnector = directoryServiceConnector;
    }

    public async Task<Result<LdapEntryDto>> Handle(CreateMsAdUserCommand request, CancellationToken cancellationToken)
    {
        var context = new LdapRequestContext(request.ServerProfile, request.CatalogType);
        var payload = new CreateMsAdUserDto(
           request.DistinguishedNameOfContainer!,
           request.GivenName,
           request.Sn,
           request.Cn,
           request.Name,
           request.DisplayName,
           request.Description,
           request.DistinguishedName,
           request.ObjectClass,
           request.SAMAccountName,
           request.UserPrincipalName,
           request.UserAccountControl,
           request.Department,
           request.TelephoneNumber,
           request.Mail,
           request.Password);

        // The new account is identified by its sAMAccountName (or its DN when none was supplied).
        var identifierAttribute = string.IsNullOrWhiteSpace(request.SAMAccountName)
           ? LdapIdentifierAttribute.DistinguishedName
           : LdapIdentifierAttribute.SAMAccountName;
        var identifier = identifierAttribute == LdapIdentifierAttribute.SAMAccountName ? request.SAMAccountName! : request.DistinguishedName!;
        var start = new AccountOperationStart(
           "CreateMsAdUser", request.ServerProfile, request.CatalogType, identifierAttribute, identifier,
           new AccountEventDetails(SamAccountName: request.SAMAccountName, DistinguishedName: request.DistinguishedName));

        return await ExecuteAccountMutationAsync("CreateMsAdUser", context, start,
           () => _directoryServiceConnector.CreateMsAdUserAsync(context, payload, cancellationToken),
           (ticket, completedUtc, result) => new AccountCreatedDomainEvent(
              ticket.EventId, request.ServerProfile, request.CatalogType, identifierAttribute, identifier, completedUtc,
              request.SAMAccountName ?? result.Value?.samAccountName,
              request.DistinguishedName ?? result.Value?.distinguishedName),
           invalidateCache: true,
           cancellationToken);
    }
}
