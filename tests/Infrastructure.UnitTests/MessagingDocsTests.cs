using System.Text.Json;
using Bitai.LDAPGateway.Infrastructure.Messaging.Intents;
using Bitai.LDAPGateway.Infrastructure.Messaging.Options;

namespace Bitai.LDAPGateway.Infrastructure.UnitTests;

/// <summary>The operational documents ship with the code: they must not drift from it.</summary>
public sealed class MessagingDocsTests
{
    private static string RepositoryFile(params string[] parts)
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Bitai.LDAPGateway.slnx")))
        {
            directory = directory.Parent;
        }

        Assert.NotNull(directory);
        return Path.Combine([directory!.FullName, .. parts]);
    }

    private static string Normalize(string sql) =>
        string.Join('\n', sql.Replace("\r\n", "\n").Split('\n').Where(l => !l.TrimStart().StartsWith("--")).Select(l => l.TrimEnd())).Trim();

    [Fact]
    public void SchemaSql_IsTheScriptTheApplicationRuns()
    {
        var published = File.ReadAllText(RepositoryFile("docs", "messaging", "schema.sql"));

        Assert.Equal(Normalize(IntentSchema.CreateScript(new MessageStoreOptions().Schema)), Normalize(published));
    }

    [Fact]
    public void RabbitMqDefinitions_DeclareTheTopologyTheGatewayPublishesTo()
    {
        var options = new RabbitMqOptions();
        using var json = JsonDocument.Parse(File.ReadAllText(RepositoryFile("docs", "messaging", "rabbitmq-definitions.json")));
        var root = json.RootElement;

        var events = root.GetProperty("exchanges").EnumerateArray().Single(e => e.GetProperty("name").GetString() == options.ExchangeName);
        Assert.Equal("topic", events.GetProperty("type").GetString());
        Assert.Equal(options.UnroutedExchangeName, events.GetProperty("arguments").GetProperty("alternate-exchange").GetString());

        var queue = root.GetProperty("queues").EnumerateArray().Single(q => q.GetProperty("name").GetString() == options.UnroutedQueueName);
        Assert.Equal("quorum", queue.GetProperty("arguments").GetProperty("x-queue-type").GetString());

        var permission = root.GetProperty("permissions").EnumerateArray().Single();
        Assert.Equal("^$", permission.GetProperty("configure").GetString()); // publish only: it can not declare anything
        Assert.Equal("^$", permission.GetProperty("read").GetString());
    }
}
