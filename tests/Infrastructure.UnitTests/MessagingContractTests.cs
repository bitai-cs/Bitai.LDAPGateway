using System.Text.Json;
using Bitai.LDAPGateway.Domain.Enums;
using Bitai.LDAPGateway.Domain.Events;
using Bitai.LDAPGateway.Infrastructure.Messaging;
using Bitai.LDAPGateway.Infrastructure.Messaging.Events;

namespace Bitai.LDAPGateway.Infrastructure.UnitTests;

public sealed class MessagingContractTests
{
    private static readonly Guid Id = Guid.Parse("0d2f6c1e-5b0e-4f55-9a43-0d6a0b8a7c11");
    private static readonly DateTime At = new(2026, 12, 4, 10, 30, 0, DateTimeKind.Utc);
    private static readonly AccountEventEnvelopeContext Context = new("corr-1", "00-0af7651916cd43dd8448eb211c80319c-b7ad6b7169203331-01");

    // Routing key

    [Theory]
    [InlineData("EDU", CatalogType.GC, AccountRoutingKey.Created, "account.edu.gc.created")]
    [InlineData("Corp_1", CatalogType.LC, AccountRoutingKey.PasswordChanged, "account.corp_1.lc.password-changed")]
    [InlineData("a-b", CatalogType.LC, AccountRoutingKey.Disabled, "account.a-b.lc.disabled")]
    public void RoutingKey_IsLowerCaseWithProfileCatalogAndAction(string profile, CatalogType catalog, string action, string expected)
    {
        Assert.Equal(expected, AccountRoutingKey.Build(profile, catalog, action));
    }

    [Theory]
    [InlineData("")]
    [InlineData("corp.eu")]      // the dot is the topic word separator
    [InlineData("corp eu")]
    [InlineData("corp/eu")]
    [InlineData("corp#")]
    [InlineData("corp*")]
    [InlineData("perú")]
    public void ProfilesThatCannotFormASegment_AreRejected_NotEscaped(string profile)
    {
        Assert.False(AccountRoutingKey.CanFormSegment(profile));
        Assert.Throws<ArgumentException>(() => AccountRoutingKey.Build(profile, CatalogType.GC, AccountRoutingKey.Created));
    }

    [Fact]
    public void ASegmentOverTheLengthLimit_IsRejected()
    {
        Assert.True(AccountRoutingKey.CanFormSegment(new string('a', AccountRoutingKey.MaxSegmentLength)));
        Assert.False(AccountRoutingKey.CanFormSegment(new string('a', AccountRoutingKey.MaxSegmentLength + 1)));
    }

    // Mapping

    [Fact]
    public void Created_MapsTheEnvelopeAndTheSpecificFields()
    {
        var (evt, key) = AccountIntegrationEventMapper.Map(
            new AccountCreatedDomainEvent(Id, "EDU", CatalogType.GC, LdapIdentifierAttribute.SAMAccountName, "jdoe", At, "jdoe", "CN=John,DC=ie"), Context);

        var created = Assert.IsType<AccountCreatedIntegrationEvent>(evt);
        Assert.Equal("account.edu.gc.created", key);
        Assert.Equal("AccountCreated", created.EventType);
        Assert.Equal(Id, created.EventId);
        Assert.Equal(1, created.SchemaVersion);
        Assert.Equal(At, created.OccurredOnUtc);
        Assert.Equal("Bitai.LDAPGateway", created.Publisher);
        Assert.Equal(AccountEventEnvelopeContext.PublisherInstance, created.PublisherInstance);
        Assert.Equal("Direct", created.Origin);
        Assert.True(created.Verified);
        Assert.Equal("corr-1", created.CorrelationId);
        Assert.Equal("00-0af7651916cd43dd8448eb211c80319c-b7ad6b7169203331-01", created.TraceParent);
        Assert.Equal(("EDU", "GC", "SAMAccountName", "jdoe"), (created.ServerProfile, created.CatalogType, created.IdentifierAttribute, created.Identifier));
        Assert.Equal("jdoe", created.SamAccountName);
        Assert.Equal("CN=John,DC=ie", created.DistinguishedName);
    }

    [Fact]
    public void Disabled_Password_Deleted_MapToTheirEventsAndKeys()
    {
        var (disabled, disabledKey) = AccountIntegrationEventMapper.Map(
            new AccountDisabledDomainEvent(Id, "EDU", CatalogType.LC, LdapIdentifierAttribute.SAMAccountName, "jdoe", At, "left company"), Context);
        var (password, passwordKey) = AccountIntegrationEventMapper.Map(
            new AccountPasswordChangedDomainEvent(Id, "EDU", CatalogType.LC, LdapIdentifierAttribute.SAMAccountName, "jdoe", At, true), Context);
        var (deleted, deletedKey) = AccountIntegrationEventMapper.Map(
            new AccountDeletedDomainEvent(Id, "EDU", CatalogType.LC, LdapIdentifierAttribute.DistinguishedName, "CN=John,DC=ie", At, "CN=John,DC=ie"), Context);

        Assert.Equal("left company", Assert.IsType<AccountDisabledIntegrationEvent>(disabled).Reason);
        Assert.True(Assert.IsType<AccountPasswordChangedIntegrationEvent>(password).MustChangeAtNextLogon);
        Assert.Equal("CN=John,DC=ie", Assert.IsType<AccountDeletedIntegrationEvent>(deleted).DistinguishedName);
        Assert.Equal(["account.edu.lc.disabled", "account.edu.lc.password-changed", "account.edu.lc.deleted"], new[] { disabledKey, passwordKey, deletedKey });
    }

    [Fact]
    public void ReconciledOrigin_AndVerifiedFlag_AreCarriedIntoTheEnvelope()
    {
        var reconciled = Context with { Origin = AccountIntegrationEvent.OriginReconciled, Verified = false };

        var (evt, _) = AccountIntegrationEventMapper.Map(
            new AccountPasswordChangedDomainEvent(Id, "EDU", CatalogType.LC, LdapIdentifierAttribute.SAMAccountName, "jdoe", At, false), reconciled);

        Assert.Equal("Reconciled", evt.Origin);
        Assert.False(evt.Verified);
    }

    [Fact]
    public void AnUnknownDomainEvent_IsNotMapped()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => AccountIntegrationEventMapper.Map(new UnknownEvent(Id, "EDU", CatalogType.GC, LdapIdentifierAttribute.SAMAccountName, "x", At), Context));
    }

    private sealed record UnknownEvent(Guid EventId, string ServerProfile, CatalogType CatalogType, LdapIdentifierAttribute IdentifierAttribute, string Identifier, DateTime OccurredOnUtc)
        : AccountDomainEvent(EventId, ServerProfile, CatalogType, IdentifierAttribute, Identifier, OccurredOnUtc);

    // Contract snapshot: renaming or removing a property is a breaking change for consumers.

    [Fact]
    public void TheEnvelopeAndEventShapes_MatchThePublishedContract()
    {
        var envelope = new[]
        {
            "EventType", "EventId", "SchemaVersion", "OccurredOnUtc", "TraceParent", "Origin", "Verified", "Publisher",
            "PublisherInstance", "CorrelationId", "ServerProfile", "CatalogType", "IdentifierAttribute", "Identifier"
        };

        Assert.Equal(envelope.Concat(["SamAccountName", "DistinguishedName"]).Order(), Names<AccountCreatedIntegrationEvent>());
        Assert.Equal(envelope.Concat(["Reason"]).Order(), Names<AccountDisabledIntegrationEvent>());
        Assert.Equal(envelope.Concat(["MustChangeAtNextLogon"]).Order(), Names<AccountPasswordChangedIntegrationEvent>());
        Assert.Equal(envelope.Concat(["DistinguishedName"]).Order(), Names<AccountDeletedIntegrationEvent>());
    }

    [Fact]
    public void NoEventCarriesAPasswordOrAFreeTextMessage()
    {
        var all = new[] { Names<AccountCreatedIntegrationEvent>(), Names<AccountDisabledIntegrationEvent>(), Names<AccountPasswordChangedIntegrationEvent>(), Names<AccountDeletedIntegrationEvent>() }
            .SelectMany(n => n);

        Assert.DoesNotContain(all, name => name.Contains("Password", StringComparison.OrdinalIgnoreCase) && name != "MustChangeAtNextLogon" && !name.StartsWith("EventType"));
        Assert.DoesNotContain("Message", all);
    }

    [Fact]
    public void TheSerializedEvent_UsesThePropertyNamesOfTheContract()
    {
        var (evt, _) = AccountIntegrationEventMapper.Map(
            new AccountPasswordChangedDomainEvent(Id, "EDU", CatalogType.GC, LdapIdentifierAttribute.SAMAccountName, "jdoe", At, true), Context);

        // Wolverine serializes with System.Text.Json web defaults: camelCase on the wire (verified end to end in the
        // integration tests against a real broker).
        using var json = JsonDocument.Parse(JsonSerializer.Serialize(evt, evt.GetType(), new JsonSerializerOptions(JsonSerializerDefaults.Web)));
        var properties = json.RootElement.EnumerateObject().Select(p => p.Name).Order().ToArray();

        Assert.Equal(Names<AccountPasswordChangedIntegrationEvent>().Select(JsonNamingPolicy.CamelCase.ConvertName).Order(), properties);
        Assert.Equal("AccountPasswordChanged", json.RootElement.GetProperty("eventType").GetString());
    }

    private static string[] Names<T>() =>
        typeof(T).GetProperties().Select(p => p.Name).Where(n => n != "EqualityContract").Order().ToArray();
}
