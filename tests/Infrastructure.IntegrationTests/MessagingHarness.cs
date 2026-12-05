using System.Text;
using Bitai.LDAPGateway.Application.Common.Interfaces;
using Bitai.LDAPGateway.Domain.Enums;
using Bitai.LDAPGateway.Domain.Events;
using Bitai.LDAPGateway.Infrastructure.Messaging;
using Bitai.LDAPGateway.Infrastructure.Messaging.Health;
using Bitai.LDAPGateway.Infrastructure.Messaging.Reconciliation;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;
using RabbitMQ.Client;
using Testcontainers.PostgreSql;
using Testcontainers.RabbitMq;
using Wolverine;

namespace Bitai.LDAPGateway.Infrastructure.IntegrationTests;

/// <summary>One PostgreSQL and one RabbitMQ container shared by every test (the tests run one at a time in a collection).</summary>
/// <remarks>The broker uses a fixed host port so that it keeps its address when a test stops and restarts it.</remarks>
public sealed class ContainersFixture : IAsyncLifetime
{
    public const int BrokerPort = 5675;

    private readonly PostgreSqlContainer _postgres = new PostgreSqlBuilder("postgres:17-alpine").Build();

    public RabbitMqContainer Broker { get; } = new RabbitMqBuilder("rabbitmq:4-management")
        .WithUsername("tester").WithPassword("tester123")
        .WithPortBinding(BrokerPort, 5672)
        .Build();

    public string PostgresConnectionString => _postgres.GetConnectionString();

    public async Task InitializeAsync() => await Task.WhenAll(_postgres.StartAsync(), Broker.StartAsync());

    public async Task DisposeAsync()
    {
        await _postgres.DisposeAsync();
        await Broker.DisposeAsync();
    }

    /// <summary>Starts the broker again (and waits until it accepts connections) if a test left it stopped.</summary>
    public async Task EnsureBrokerRunningAsync()
    {
        await Broker.StartAsync();
        await TestWait.UntilAsync(async () =>
        {
            try { await using var _ = await new ConnectionFactory { HostName = "localhost", Port = BrokerPort, UserName = "tester", Password = "tester123" }.CreateConnectionAsync(); return true; }
            catch { return false; }
        }, TimeSpan.FromSeconds(60), "the broker to accept connections");
    }
}

[CollectionDefinition(Name)]
public sealed class MessagingCollection : ICollectionFixture<ContainersFixture>
{
    public const string Name = "messaging";
}

public static class TestWait
{
    public static async Task UntilAsync(Func<Task<bool>> condition, TimeSpan timeout, string what)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            if (await condition()) return;
            await Task.Delay(250);
        }

        throw new TimeoutException($"Timed out after {timeout.TotalSeconds:F0}s waiting for {what}.");
    }
}

/// <summary>Names that make a harness independent of the others; reuse them to simulate a restart of the same service.</summary>
public sealed record HarnessNames(string Exchange, string Schema, string WolverineSchema)
{
    public static HarnessNames New()
    {
        var id = Guid.NewGuid().ToString("N")[..8];
        return new($"it.{id}", $"s_{id}", $"w_{id}");
    }

    public string UnroutedQueue => $"{Exchange}.unrouted";
}

/// <summary>A complete service host (Wolverine + intent store + monitor) wired exactly like the API does it.</summary>
public sealed class MessagingHarness : IAsyncDisposable
{
    private readonly IHost _host;
    private readonly NpgsqlDataSource _assertions;

    private MessagingHarness(IHost host, HarnessNames names, string connectionString, ScriptedProbe probe, RecordingInvalidator cache)
    {
        _host = host;
        Names = names;
        Probe = probe;
        Cache = cache;
        _assertions = NpgsqlDataSource.Create(connectionString);
    }

    public HarnessNames Names { get; }
    public ScriptedProbe Probe { get; }
    public RecordingInvalidator Cache { get; }
    public IntentReconciler Reconciler => _host.Services.GetRequiredService<IntentReconciler>();
    public OutboxBacklogMonitor Monitor => _host.Services.GetRequiredService<OutboxBacklogMonitor>();

    public static async Task<MessagingHarness> StartAsync(
        ContainersFixture containers,
        HarnessNames? names = null,
        Dictionary<string, string?>? overrides = null,
        string? connectionString = null)
    {
        names ??= HarnessNames.New();
        connectionString ??= containers.PostgresConnectionString;

        var values = new Dictionary<string, string?>
        {
            ["RabbitMq:Enabled"] = "true",
            ["RabbitMq:HostName"] = "localhost",
            ["RabbitMq:Port"] = ContainersFixture.BrokerPort.ToString(),
            ["RabbitMq:UserName"] = "tester",
            ["RabbitMq:Password"] = "tester123",
            ["RabbitMq:ExchangeName"] = names.Exchange,
            ["RabbitMq:AutoProvision"] = "true",
            ["MessageStore:ConnectionString"] = connectionString,
            ["MessageStore:Schema"] = names.Schema,
            ["MessageStore:WolverineSchema"] = names.WolverineSchema,
            ["MessageStore:CircuitBreaker:RefreshInterval"] = "00:00:01",
            // Reconciliation is driven by the tests (ReconcileBatchAsync) unless a test turns the background loop on.
            ["MessageStore:Reconciler:Enabled"] = "false",
            ["MessageStore:Reconciler:OrphanAge"] = "00:00:00"
        };
        foreach (var (key, value) in overrides ?? []) values[key] = value;

        var configuration = new ConfigurationBuilder().AddInMemoryCollection(values).Build();
        var environment = new TestEnvironment();

        var probe = new ScriptedProbe();
        var cache = new RecordingInvalidator();

        var host = await Host.CreateDefaultBuilder()
            .UseEnvironment(Environments.Development)
            .ConfigureLogging(logging => logging.SetMinimumLevel(LogLevel.Critical))
            .ConfigureServices(services =>
            {
                services.AddAccountEventMessaging(configuration, environment);

                // The real probe needs an LDAP server; tests script what the directory "shows". The last registration wins.
                services.RemoveAll<IAccountStateProbe>();
                services.AddSingleton<IAccountStateProbe>(probe);
                services.AddSingleton<IProfileCacheInvalidator>(cache);
            })
            .UseWolverine(options => options.ConfigureAccountEventMessaging(configuration, environment))
            .StartAsync();

        return new MessagingHarness(host, names, connectionString, probe, cache);
    }

    public async Task StopHostAsync() => await _host.StopAsync(TimeSpan.FromSeconds(20));

    public T Service<T>() where T : notnull => _host.Services.GetRequiredService<T>();

    public async Task<(AccountOperationTicket Ticket, AccountOperationStart Start)> BeginAsync(
        string profile = "EDU", string identifier = "jdoe", CatalogType catalog = CatalogType.LC,
        string operation = "DisableMsAdUser", AccountEventDetails? details = null)
    {
        await using var scope = _host.Services.CreateAsyncScope();
        var start = new AccountOperationStart(operation, profile, catalog, LdapIdentifierAttribute.SAMAccountName, identifier, details ?? new AccountEventDetails(Reason: "test"));
        var ticket = await scope.ServiceProvider.GetRequiredService<IAccountOperationJournal>().BeginAsync(start, CancellationToken.None);
        return (ticket, start);
    }

    public async Task CompleteAsync(AccountOperationTicket ticket, AccountOperationStart start, bool includeReason = true)
    {
        await using var scope = _host.Services.CreateAsyncScope();
        // The completion event of the operation that was started (independent of the production rebuild in the reconciler).
        var now = DateTime.UtcNow;
        AccountDomainEvent domainEvent = start.Operation switch
        {
            "CreateMsAdUser" => new AccountCreatedDomainEvent(ticket.EventId, start.ServerProfile, start.CatalogType, start.IdentifierAttribute, start.Identifier, now, start.Details.SamAccountName, start.Details.DistinguishedName),
            "SetMsAdUserPassword" => new AccountPasswordChangedDomainEvent(ticket.EventId, start.ServerProfile, start.CatalogType, start.IdentifierAttribute, start.Identifier, now, start.Details.MustChangeAtNextLogon ?? false),
            "DeleteMsAdUser" => new AccountDeletedDomainEvent(ticket.EventId, start.ServerProfile, start.CatalogType, start.IdentifierAttribute, start.Identifier, now, start.Details.DistinguishedName),
            _ => new AccountDisabledDomainEvent(ticket.EventId, start.ServerProfile, start.CatalogType, start.IdentifierAttribute, start.Identifier, now, includeReason ? "test" : null)
        };
        await scope.ServiceProvider.GetRequiredService<IAccountOperationJournal>().CompleteAsync(ticket, domainEvent, CancellationToken.None);
    }

    /// <summary>Begin + directory success + confirm: the whole successful path of one mutation.</summary>
    public async Task<Guid> RunSuccessfulMutationAsync(string profile = "EDU", string identifier = "jdoe")
    {
        var (ticket, start) = await BeginAsync(profile, identifier);
        await CompleteAsync(ticket, start);
        return ticket.EventId;
    }

    public async Task FailAsync(AccountOperationTicket ticket)
    {
        await using var scope = _host.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<IAccountOperationJournal>().FailAsync(ticket, CancellationToken.None);
    }

    /// <summary>Simulates a handler that died: its lease ran out <paramref name="ago"/> ago (database clock).</summary>
    public Task ExpireLeaseAsync(Guid eventId, TimeSpan? ago = null) =>
        ExecuteAsync($"update {Names.Schema}.ldap_operation_intent set lease_until_utc = now() - interval '{(int)(ago ?? TimeSpan.FromMinutes(1)).TotalSeconds} seconds' where event_id = '{eventId}'");

    public Task AgeAsync(Guid eventId, TimeSpan age) =>
        ExecuteAsync($"update {Names.Schema}.ldap_operation_intent set created_utc = now() - interval '{(long)age.TotalSeconds} seconds', confirmed_utc = case when confirmed_utc is null then null else now() - interval '{(long)age.TotalSeconds} seconds' end, ldap_completed_utc = case when ldap_completed_utc is null then null else now() - interval '{(long)age.TotalSeconds} seconds' end where event_id = '{eventId}'");

    // Assertions over PostgreSQL

    public async Task<T> ScalarAsync<T>(string sql)
    {
        await using var command = _assertions.CreateCommand(sql);
        var value = await command.ExecuteScalarAsync();
        return value is null or DBNull ? default! : (T)Convert.ChangeType(value, typeof(T));
    }

    public Task ExecuteAsync(string sql) => ScalarAsync<object?>(sql);

    public Task<string> IntentStatusAsync(Guid eventId) =>
        ScalarAsync<string>($"select status from {Names.Schema}.ldap_operation_intent where event_id = '{eventId}'");

    public Task<bool> IsAmbiguousAsync(Guid eventId) =>
        ScalarAsync<bool>($"select ambiguous from {Names.Schema}.ldap_operation_intent where event_id = '{eventId}'");

    public Task<long> OutboxCountAsync() =>
        ScalarAsync<long>($"select count(*) from {Names.WolverineSchema}.wolverine_outgoing_envelopes");

    public Task<long> IntentCountAsync() =>
        ScalarAsync<long>($"select count(*) from {Names.Schema}.ldap_operation_intent");

    public async ValueTask DisposeAsync()
    {
        try { await _host.StopAsync(TimeSpan.FromSeconds(20)); } catch { /* already stopped */ }
        _host.Dispose();
        await _assertions.DisposeAsync();
    }

    private sealed class TestEnvironment : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = Environments.Development;
        public string ApplicationName { get; set; } = "Bitai.LDAPGateway.IntegrationTests";
        public string ContentRootPath { get; set; } = ".";
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }
}

/// <summary>A consumer: its own quorum queue bound to the gateway exchange, read with basic.get.</summary>
public sealed class BrokerConsumer : IAsyncDisposable
{
    private readonly IConnection _connection;
    private readonly IChannel _channel;

    private BrokerConsumer(IConnection connection, IChannel channel, string queue)
    {
        _connection = connection;
        _channel = channel;
        Queue = queue;
    }

    public string Queue { get; }

    public static async Task<BrokerConsumer> BindAsync(string exchange, string bindingKey)
    {
        var factory = new ConnectionFactory { HostName = "localhost", Port = ContainersFixture.BrokerPort, UserName = "tester", Password = "tester123" };
        var connection = await factory.CreateConnectionAsync();
        var channel = await connection.CreateChannelAsync();
        var queue = $"consumer.{Guid.NewGuid():N}"[..20];

        await channel.QueueDeclareAsync(queue, durable: true, exclusive: false, autoDelete: false,
            arguments: new Dictionary<string, object?> { ["x-queue-type"] = "quorum" });
        await channel.QueueBindAsync(queue, exchange, bindingKey);

        return new BrokerConsumer(connection, channel, queue);
    }

    /// <summary>Declares what the infrastructure-as-code declares in production: exchange with alternate exchange, catch-all queue and one consumer queue.</summary>
    public static async Task<BrokerConsumer> DeclareTopologyAsync(string exchange, string unroutedQueue, string bindingKey)
    {
        var factory = new ConnectionFactory { HostName = "localhost", Port = ContainersFixture.BrokerPort, UserName = "tester", Password = "tester123" };
        var connection = await factory.CreateConnectionAsync();
        var channel = await connection.CreateChannelAsync();
        var quorum = new Dictionary<string, object?> { ["x-queue-type"] = "quorum" };

        await channel.ExchangeDeclareAsync(unroutedQueue, "fanout", durable: true);
        await channel.QueueDeclareAsync(unroutedQueue, durable: true, exclusive: false, autoDelete: false, arguments: quorum);
        await channel.QueueBindAsync(unroutedQueue, unroutedQueue, string.Empty);
        await channel.ExchangeDeclareAsync(exchange, "topic", durable: true, autoDelete: false,
            arguments: new Dictionary<string, object?> { ["alternate-exchange"] = unroutedQueue });

        var queue = $"consumer.{Guid.NewGuid():N}"[..20];
        await channel.QueueDeclareAsync(queue, durable: true, exclusive: false, autoDelete: false, arguments: quorum);
        await channel.QueueBindAsync(queue, exchange, bindingKey);

        return new BrokerConsumer(connection, channel, queue);
    }

    /// <summary>Reads the queue until it is empty and a quiet period has passed; returns every message received.</summary>
    public async Task<List<Received>> DrainAsync(int expectedAtLeast, TimeSpan timeout)
    {
        var received = new List<Received>();
        var deadline = DateTime.UtcNow + timeout;

        while (DateTime.UtcNow < deadline && received.Count < expectedAtLeast)
        {
            var result = await _channel.BasicGetAsync(Queue, autoAck: true);
            if (result is null) { await Task.Delay(250); continue; }
            received.Add(new Received(result.RoutingKey, Encoding.UTF8.GetString(result.Body.ToArray()), result.BasicProperties));
        }

        return received;
    }

    public async Task<uint> CountAsync(string? queue = null) => (await _channel.QueueDeclarePassiveAsync(queue ?? Queue)).MessageCount;

    public async ValueTask DisposeAsync()
    {
        await _channel.DisposeAsync();
        await _connection.DisposeAsync();
    }

    public sealed record Received(string RoutingKey, string Body, IReadOnlyBasicProperties Properties);
}

/// <summary>What the directory "shows" for each account identifier; the default is "could not answer".</summary>
public sealed class ScriptedProbe : IAccountStateProbe
{
    private readonly Dictionary<string, AccountProbeResult> _answers = new(StringComparer.OrdinalIgnoreCase);
    private int _calls;

    public int Calls => Volatile.Read(ref _calls);
    public Func<string, CancellationToken, Task<AccountProbeResult>>? Custom { get; set; }

    public void Show(string identifier, AccountProbeResult result)
    {
        lock (_answers) _answers[identifier] = result;
    }

    public Task<AccountProbeResult> ProbeAsync(string serverProfile, CatalogType catalogType, LdapIdentifierAttribute identifierAttribute, string identifier, CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref _calls);

        if (Custom is not null) return Custom(identifier, cancellationToken);

        lock (_answers) return Task.FromResult(_answers.GetValueOrDefault(identifier, AccountProbeResult.Unknown));
    }
}

public sealed class RecordingInvalidator : IProfileCacheInvalidator
{
    private readonly List<(string Operation, string Profile)> _calls = [];

    /// <summary>Runs when an invalidation is requested, to observe the world at that exact moment.</summary>
    public Func<Task>? OnInvalidate { get; set; }

    public IReadOnlyList<(string Operation, string Profile)> Calls { get { lock (_calls) return [.. _calls]; } }

    public async Task InvalidateProfileAsync(string operationName, string serverProfile)
    {
        lock (_calls) _calls.Add((operationName, serverProfile));
        if (OnInvalidate is not null) await OnInvalidate();
    }
}
