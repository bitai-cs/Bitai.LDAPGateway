using System.Text.Json;
using System.Text.Json.Nodes;
using Bitai.LDAPGateway.Domain.Enums;
using Bitai.LDAPGateway.Domain.Events;
using Bitai.LDAPGateway.Infrastructure.Messaging.Events;
using Json.Schema;

namespace Bitai.LDAPGateway.Infrastructure.UnitTests;

/// <summary>The published JSON Schemas are the contract consumers code against: they must describe what is really sent.</summary>
public sealed class MessagingSchemaTests
{
    private static readonly Guid Id = Guid.Parse("0d2f6c1e-5b0e-4f55-9a43-0d6a0b8a7c11");
    private static readonly DateTime At = new(2026, 12, 4, 10, 30, 0, DateTimeKind.Utc);
    private static readonly JsonSerializerOptions Wire = new(JsonSerializerDefaults.Web);
    private static readonly EvaluationOptions Strict = new() { RequireFormatValidation = true, OutputFormat = OutputFormat.List };

    private static EvaluationResults Check(JsonSchema schema, JsonNode instance)
    {
        using var document = JsonDocument.Parse(instance.ToJsonString());
        return schema.Evaluate(document.RootElement.Clone(), Strict);
    }

    private static string SchemaPath(string name)
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Bitai.LDAPGateway.slnx"))) directory = directory.Parent;
        Assert.NotNull(directory);
        return Path.Combine(directory!.FullName, "docs", "messaging", "schemas", $"{name}.v1.schema.json");
    }

    // A schema registers its $id globally, so each file is loaded once.
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, JsonSchema> Loaded = new();

    private static JsonSchema Load(string name) => Loaded.GetOrAdd(name, n => JsonSchema.FromText(File.ReadAllText(SchemaPath(n))));

    private static AccountEventEnvelopeContext Context(string origin = AccountIntegrationEvent.OriginDirect, bool verified = true) =>
        new("corr-1", "00-0af7651916cd43dd8448eb211c80319c-b7ad6b7169203331-01", origin, verified);

    private static JsonNode Serialize(AccountDomainEvent evt, AccountEventEnvelopeContext context)
    {
        var (integration, _) = AccountIntegrationEventMapper.Map(evt, context);
        return JsonNode.Parse(JsonSerializer.Serialize(integration, integration.GetType(), Wire))!;
    }

    public static IEnumerable<object[]> Events()
    {
        yield return ["account-created", new AccountCreatedDomainEvent(Id, "EDU", CatalogType.LC, LdapIdentifierAttribute.SAMAccountName, "jdoe", At, "jdoe", "CN=John,DC=ie")];
        yield return ["account-created", new AccountCreatedDomainEvent(Id, "EDU", CatalogType.LC, LdapIdentifierAttribute.DistinguishedName, "CN=John,DC=ie", At, null, null)];
        yield return ["account-disabled", new AccountDisabledDomainEvent(Id, "Corp_1", CatalogType.GC, LdapIdentifierAttribute.SAMAccountName, "jdoe", At, "left company")];
        yield return ["account-disabled", new AccountDisabledDomainEvent(Id, "EDU", CatalogType.LC, LdapIdentifierAttribute.SAMAccountName, "jdoe", At, null)];
        yield return ["account-password-changed", new AccountPasswordChangedDomainEvent(Id, "EDU", CatalogType.LC, LdapIdentifierAttribute.SAMAccountName, "jdoe", At, true)];
        yield return ["account-deleted", new AccountDeletedDomainEvent(Id, "EDU", CatalogType.LC, LdapIdentifierAttribute.DistinguishedName, "CN=John,DC=ie", At, "CN=John,DC=ie")];
        yield return ["account-deleted", new AccountDeletedDomainEvent(Id, "EDU", CatalogType.LC, LdapIdentifierAttribute.SAMAccountName, "jdoe", At, null)];
    }

    [Theory]
    [MemberData(nameof(Events))]
    public void EveryEventTheGatewaySends_ValidatesAgainstItsPublishedSchema(string schemaName, AccountDomainEvent evt)
    {
        var result = Check(Load(schemaName), Serialize(evt, Context()));

        Assert.True(result.IsValid, string.Join("; ", result.Details.Where(d => !d.IsValid).Select(d => $"{d.InstanceLocation}: {string.Join(",", d.Errors?.Values ?? Enumerable.Empty<string>())}")));
    }

    [Theory]
    [MemberData(nameof(Events))]
    public void AReconciledEvent_ValidatesToo(string schemaName, AccountDomainEvent evt)
    {
        var result = Check(Load(schemaName), Serialize(evt, Context(AccountIntegrationEvent.OriginReconciled, verified: false)));

        Assert.True(result.IsValid);
    }

    [Fact]
    public void ASchemaRejectsMessagesThatBreakTheContract()
    {
        var schema = Load("account-disabled");
        var good = Serialize(new AccountDisabledDomainEvent(Id, "EDU", CatalogType.LC, LdapIdentifierAttribute.SAMAccountName, "jdoe", At, "x"), Context());

        JsonNode Mutate(Action<JsonObject> change) { var copy = JsonNode.Parse(good.ToJsonString())!; change(copy.AsObject()); return copy; }

        Assert.False(Check(schema, Mutate(o => o.Remove("eventId"))).IsValid);                         // required
        Assert.False(Check(schema, Mutate(o => o["eventId"] = "not-a-guid")).IsValid);                // format
        Assert.False(Check(schema, Mutate(o => o["schemaVersion"] = 2)).IsValid);                      // another version
        Assert.False(Check(schema, Mutate(o => o["origin"] = "Somewhere")).IsValid);                   // enum
        Assert.False(Check(schema, Mutate(o => o["eventType"] = "AccountDeleted")).IsValid);           // wrong schema
        Assert.False(Check(schema, Mutate(o => o["occurredOnUtc"] = "yesterday")).IsValid);            // date-time
        Assert.True(Check(schema, Mutate(o => o["somethingNew"] = 1)).IsValid);                        // additive change: ignore unknown
    }

    [Theory]
    [InlineData("account-created", typeof(AccountCreatedIntegrationEvent))]
    [InlineData("account-disabled", typeof(AccountDisabledIntegrationEvent))]
    [InlineData("account-password-changed", typeof(AccountPasswordChangedIntegrationEvent))]
    [InlineData("account-deleted", typeof(AccountDeletedIntegrationEvent))]
    public void TheSchemaListsExactlyTheEventProperties_SoARenameOrAdditionCannotGoUnnoticed(string schemaName, Type eventType)
    {
        using var document = JsonDocument.Parse(File.ReadAllText(SchemaPath(schemaName)));
        var described = document.RootElement.GetProperty("properties").EnumerateObject().Select(p => p.Name).Order().ToArray();
        var required = document.RootElement.GetProperty("required").EnumerateArray().Select(e => e.GetString()!).Order().ToArray();
        var actual = eventType.GetProperties().Where(p => p.Name != "EqualityContract")
            .Select(p => JsonNamingPolicy.CamelCase.ConvertName(p.Name)).Order().ToArray();

        Assert.Equal(actual, described);
        Assert.Equal(actual, required);
    }

    [Fact]
    public void NoSchemaDescribesAPasswordField()
    {
        foreach (var name in new[] { "account-created", "account-disabled", "account-password-changed", "account-deleted" })
        {
            using var document = JsonDocument.Parse(File.ReadAllText(SchemaPath(name)));
            var properties = document.RootElement.GetProperty("properties").EnumerateObject().Select(p => p.Name);
            Assert.DoesNotContain(properties, p => p.Contains("password", StringComparison.OrdinalIgnoreCase) && p != "mustChangeAtNextLogon" && p != "eventType");
        }
    }
}
