using Bitai.LDAPGateway.Infrastructure.Messaging.Options;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Options;
using Npgsql;
using RabbitMQ.Client;

namespace Bitai.LDAPGateway.Infrastructure.Messaging.Health;

/// <summary>
/// Informational health of the messaging feature: PostgreSQL, the broker, the Outbox backlog and the circuit breaker.
/// It is <b>not</b> part of <c>/health/ready</c>: reads and authentication keep working when mutations cannot.
/// </summary>
/// <remarks>The output contains counts and ages only; never account identifiers.</remarks>
public sealed class MessagingHealthCheck : IHealthCheck
{
    public const string Tag = "messaging";
    private static readonly TimeSpan BrokerProbeCacheTime = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan ProbeTimeout = TimeSpan.FromSeconds(3);

    private readonly NpgsqlDataSource _dataSource;
    private readonly IOutboxBacklog _backlog;
    private readonly RabbitMqOptions _rabbit;
    private readonly MessageStoreOptions _store;
    private readonly TimeProvider _timeProvider;

    private readonly SemaphoreSlim _probeLock = new(1, 1);
    private DateTime _brokerCheckedUtc = DateTime.MinValue;
    private string? _brokerError;

    public MessagingHealthCheck(
        NpgsqlDataSource dataSource,
        IOutboxBacklog backlog,
        IOptions<RabbitMqOptions> rabbit,
        IOptions<MessageStoreOptions> store,
        TimeProvider? timeProvider = null)
    {
        _dataSource = dataSource;
        _backlog = backlog;
        _rabbit = rabbit.Value;
        _store = store.Value;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
    {
        var snapshot = _backlog.Snapshot;
        var postgresError = await ProbePostgresAsync(cancellationToken);
        var brokerError = await ProbeBrokerAsync(cancellationToken);

        var data = new Dictionary<string, object>
        {
            ["postgres"] = postgresError ?? "reachable",
            ["rabbitmq"] = brokerError ?? "reachable",
            ["outboxRows"] = snapshot.Rows,
            ["outboxSizeBytes"] = snapshot.SizeBytes,
            ["outboxOldestAgeSeconds"] = snapshot.OldestAge?.TotalSeconds ?? 0,
            ["outboxMaxAttempts"] = snapshot.MaxAttempts,
            ["openIntents"] = snapshot.OpenIntents,
            ["orphanedIntents"] = snapshot.OrphanedIntents,
            ["circuitBreakerOpen"] = snapshot.CircuitBreakerOpen
        };

        if (postgresError is not null)
        {
            return HealthCheckResult.Unhealthy("PostgreSQL is unreachable: account changes return 503.", data: data);
        }

        if (snapshot.CircuitBreakerOpen)
        {
            return HealthCheckResult.Unhealthy("The outbox backlog circuit breaker is open: account changes return 503.", data: data);
        }

        var thresholds = _store.Health;
        var age = snapshot.OldestAge ?? TimeSpan.Zero;

        if (snapshot.Rows >= thresholds.UnhealthyRows || age >= thresholds.UnhealthyOldestAge)
        {
            return HealthCheckResult.Unhealthy("The outbox backlog is over the critical threshold.", data: data);
        }

        if (brokerError is not null || snapshot.Rows >= thresholds.DegradedRows || age >= thresholds.DegradedOldestAge || snapshot.OrphanedIntents > 0)
        {
            return HealthCheckResult.Degraded(
                brokerError is not null ? "RabbitMQ is unreachable: events accumulate in the outbox." : "Events are pending or intents are orphaned.",
                data: data);
        }

        return HealthCheckResult.Healthy("Messaging is operating normally.", data);
    }

    private async Task<string?> ProbePostgresAsync(CancellationToken cancellationToken)
    {
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(ProbeTimeout);

            await using var command = _dataSource.CreateCommand("select 1");
            await command.ExecuteScalarAsync(timeout.Token);
            return null;
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            return ex.GetType().Name;
        }
    }

    /// <summary>Opens and closes a broker connection; the result is cached so a polling monitor does not hammer the broker.</summary>
    private async Task<string?> ProbeBrokerAsync(CancellationToken cancellationToken)
    {
        await _probeLock.WaitAsync(cancellationToken);
        try
        {
            var now = _timeProvider.GetUtcNow().UtcDateTime;
            if (now - _brokerCheckedUtc < BrokerProbeCacheTime)
            {
                return _brokerError;
            }

            try
            {
                var factory = new ConnectionFactory
                {
                    HostName = _rabbit.HostName,
                    Port = _rabbit.Port,
                    VirtualHost = _rabbit.VirtualHost,
                    UserName = _rabbit.UserName,
                    Password = _rabbit.Password ?? string.Empty,
                    RequestedConnectionTimeout = ProbeTimeout,
                    Ssl = new SslOption { Enabled = _rabbit.UseTls, ServerName = _rabbit.HostName }
                };

                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timeout.CancelAfter(ProbeTimeout);

                await using var connection = await factory.CreateConnectionAsync(timeout.Token);
                _brokerError = null;
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                _brokerError = ex.GetType().Name;
            }

            _brokerCheckedUtc = now;
            return _brokerError;
        }
        finally
        {
            _probeLock.Release();
        }
    }
}

/// <summary>Health check used when messaging is switched off, so <c>/health/messaging</c> always answers.</summary>
public sealed class MessagingDisabledHealthCheck : IHealthCheck
{
    public Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default) =>
        Task.FromResult(HealthCheckResult.Healthy("Messaging is disabled in this environment."));
}
