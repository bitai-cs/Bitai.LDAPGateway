using Bitai.LDAPGateway.Domain.Abstractions;
using Bitai.LDAPGateway.Domain.Enums;
using Bitai.LDAPGateway.Domain.Events;

namespace Bitai.LDAPGateway.Domain.UnitTests;

public sealed class AccountDomainEventsTests
{
   private static readonly Guid Id = Guid.Parse("0d2f6c1e-5b0e-4f55-9a43-0d6a0b8a7c11");
   private static readonly DateTime At = new(2026, 12, 4, 10, 30, 0, DateTimeKind.Utc);

   [Fact]
   public void Created_StoresTheCommonAndSpecificData()
   {
      var e = new AccountCreatedDomainEvent(Id, "EDU", CatalogType.LC, LdapIdentifierAttribute.SAMAccountName, "jdoe", At, "jdoe", "CN=J,DC=x");

      Assert.Equal((Id, "EDU", CatalogType.LC, LdapIdentifierAttribute.SAMAccountName, "jdoe", At), (e.EventId, e.ServerProfile, e.CatalogType, e.IdentifierAttribute, e.Identifier, e.OccurredOnUtc));
      Assert.Equal(("jdoe", "CN=J,DC=x"), (e.SamAccountName, e.DistinguishedName));
   }

   [Fact]
   public void Disabled_Password_Deleted_StoreTheirSpecificData()
   {
      Assert.Equal("left", new AccountDisabledDomainEvent(Id, "EDU", CatalogType.LC, LdapIdentifierAttribute.SAMAccountName, "jdoe", At, "left").Reason);
      Assert.True(new AccountPasswordChangedDomainEvent(Id, "EDU", CatalogType.LC, LdapIdentifierAttribute.SAMAccountName, "jdoe", At, true).MustChangeAtNextLogon);
      Assert.Equal("CN=J,DC=x", new AccountDeletedDomainEvent(Id, "EDU", CatalogType.LC, LdapIdentifierAttribute.DistinguishedName, "CN=J,DC=x", At, "CN=J,DC=x").DistinguishedName);
   }

   [Fact]
   public void EveryAccountEventIsADomainEvent_AndTheyAreValueEqual()
   {
      AccountDomainEvent[] events =
      [
         new AccountCreatedDomainEvent(Id, "EDU", CatalogType.LC, LdapIdentifierAttribute.SAMAccountName, "jdoe", At, null, null),
         new AccountDisabledDomainEvent(Id, "EDU", CatalogType.LC, LdapIdentifierAttribute.SAMAccountName, "jdoe", At, null),
         new AccountPasswordChangedDomainEvent(Id, "EDU", CatalogType.LC, LdapIdentifierAttribute.SAMAccountName, "jdoe", At, false),
         new AccountDeletedDomainEvent(Id, "EDU", CatalogType.LC, LdapIdentifierAttribute.SAMAccountName, "jdoe", At, null)
      ];

      Assert.All(events, e => Assert.IsAssignableFrom<IDomainEvent>(e));
      Assert.Equal(
         new AccountDisabledDomainEvent(Id, "EDU", CatalogType.LC, LdapIdentifierAttribute.SAMAccountName, "jdoe", At, "x"),
         new AccountDisabledDomainEvent(Id, "EDU", CatalogType.LC, LdapIdentifierAttribute.SAMAccountName, "jdoe", At, "x"));
   }

   [Fact]
   public void NoAccountEventCanCarryAPassword()
   {
      var types = new[] { typeof(AccountCreatedDomainEvent), typeof(AccountDisabledDomainEvent), typeof(AccountPasswordChangedDomainEvent), typeof(AccountDeletedDomainEvent) };
      var names = types.SelectMany(t => t.GetProperties()).Select(p => p.Name).Distinct();

      Assert.DoesNotContain(names, n => n.Contains("Password", StringComparison.OrdinalIgnoreCase) && n != "MustChangeAtNextLogon");
      Assert.DoesNotContain(names, n => n.Contains("Secret", StringComparison.OrdinalIgnoreCase));
   }
}
