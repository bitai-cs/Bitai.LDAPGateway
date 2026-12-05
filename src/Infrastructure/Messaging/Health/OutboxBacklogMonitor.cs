using Bitai.LDAPGateway.Application.Common.Exceptions;
using Bitai.LDAPGateway.Infrastructure.Messaging.Intents;
using Bitai.LDAPGateway.Infrastructure.Messaging.Options;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;

namespace Bitai.LDAPGateway.Infrastructure.Messaging.Health;

/// <summary>
/// Measures the Outbox and the open intents on a timer and keeps the result in memory. Requests read the cached
/// state (the circuit breaker costs no query per request).
/// </summary>
/// <remarks>
/// Spike S4: on 100,000 rows each query takes 5-30 ms. The Outbox has no creation column, so the oldest age is derived
/// from the envelope id: a sequential GUID whose first 16 hex digits are the creation time in .NET ticks. If a Wolverine
/// upgrade changes that, the age becomes unknown (null), a warning is logged once and the other limits still apply.
/// </remarks>
public sealed class OutboxBacklogMonitor : BackgroundService, IOutboxBacklog, IOutboxCircuitBreaker
{
    private static readonly TimeSpan OrphanAge = TimeSpan.FromMinutes(2);

    private readonly NpgsqlDataSource _dataSource;
    private readonly MessageStoreOptions _options;
    private readonly ILogger<OutboxBacklogMonitor> _logger;
    private readonly TimeProvider _timeProvider;
    private volatile OutboxBacklogSnapshot _snapshot = OutboxBacklogSnapshot.Empty;
    private bool _warnedAboutUnknownIdFormat;

    public OutboxBacklogMonitor(
        NpgsqlDataSource dataSource,
        IOptions<MessageStoreOptions> options,
        ILogger<OutboxBacklogMonitor> logger,
        TimeProvider? timeProvider = null)
    {
        _dataSource = dataSource;
        _options = options.Value;
        _logger = logger;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public OutboxBacklogSnapshot Snapshot => _snapshot;

    public void ThrowIfOpen()
    {
        if (!_snapshot.CircuitBreakerOpen)
        {
            return;
        }

        MessagingMetrics.CircuitBreakerRejections.Add(1);
        throw new MessagingUnavailableException(
            "Account changes are temporarily suspended: the outbound event backlog is over its limit.",
            retryAfter: TimeSpan.FromSeconds(60));
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(_options.CircuitBreaker.RefreshInterval, _timeProvider);

        do
        {
            await RefreshAsync(stoppingToken);
        }
        while (await WaitAsync(timer, stoppingToken));
    }

    private static async Task<bool> WaitAsync(PeriodicTimer timer, CancellationToken token)
    {
        try { return await timer.WaitForNextTickAsync(token); }
        catch (OperationCanceledException) { return false; }
    }

    /// <summary>Measures once and publishes the result. Exposed for tests.</summary>
    public async Task RefreshAsync(CancellationToken cancellationToken)
    {
        var previous = _snapshot;

        try
        {
            var measured = await MeasureAsync(cancellationToken);
            var open = CircuitBreakerPolicy.Evaluate(previous.CircuitBreakerOpen, measured.Rows, measured.SizeBytes, measured.OldestAge, _options.CircuitBreaker);

            if (open != previous.CircuitBreakerOpen)
            {
                _logger.LogWarning(
                    "Outbox circuit breaker {State}: rows={Rows}, sizeBytes={SizeBytes}, oldestAgeSeconds={OldestAgeSeconds}.",
                    open ? "OPENED (mutations return 503)" : "closed", measured.Rows, measured.SizeBytes, measured.OldestAge?.TotalSeconds);
            }

            _snapshot = measured with { CircuitBreakerOpen = open };
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            // Keep the last good numbers and the breaker state: PostgreSQL being down is handled by the intent insert (503).
            _logger.LogWarning(ex, "Could not measure the outbox backlog.");
            _snapshot = previous with { MeasurementError = ex.GetType().Name };
        }
    }

    private async Task<OutboxBacklogSnapshot> MeasureAsync(CancellationToken cancellationToken)
    {
        var outbox = SqlIdentifier.Qualify(_options.WolverineSchema, "wolverine_outgoing_envelopes");
        var intents = SqlIdentifier.Qualify(_options.Schema, IntentSchema.TableName);

        var sql = $"""
            select
              (select count(*) from {outbox}),
              (select pg_total_relation_size('{outbox}')),
              (select coalesce(max(attempts), 0) from {outbox}),
              (select id from {outbox} order by id limit 1),
              (select count(*) from {intents} where status in ('Pending','Processing')),
              (select count(*) from {intents} where status in ('Pending','Processing') and lease_until_utc < now() - make_interval(secs => @orphanSeconds)),
              (select count(*) from {intents} where status in ('Pending','Processing') and attempt_count >= @stuckAttempts)
            """;

        try
        {
            await using var command = _dataSource.CreateCommand(sql);
            command.Parameters.AddWithValue("orphanSeconds", OrphanAge.TotalSeconds);
            command.Parameters.AddWithValue("stuckAttempts", _options.Reconciler.AlertAfterAttempts);
            command.CommandTimeout = Math.Max(5, _options.CommandTimeoutSeconds);

            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            await reader.ReadAsync(cancellationToken);

            var oldestId = reader.IsDBNull(3) ? (Guid?)null : reader.GetGuid(3);

            return new OutboxBacklogSnapshot(
                Rows: reader.GetInt64(0),
                SizeBytes: reader.GetInt64(1),
                OldestAge: oldestId is null ? null : AgeFromEnvelopeId(oldestId.Value),
                MaxAttempts: reader.GetInt64(2),
                OpenIntents: reader.GetInt64(4),
                OrphanedIntents: reader.GetInt64(5),
                CircuitBreakerOpen: false,
                MeasuredUtc: _timeProvider.GetUtcNow().UtcDateTime,
                MeasurementError: null,
                StuckIntents: reader.GetInt64(6));
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.UndefinedTable)
        {
            // Wolverine or the intent table is not created yet (first start): nothing is pending.
            return OutboxBacklogSnapshot.Empty with { MeasuredUtc = _timeProvider.GetUtcNow().UtcDateTime };
        }
    }

    private TimeSpan? AgeFromEnvelopeId(Guid id) => AgeFromEnvelopeId(id, _timeProvider.GetUtcNow().UtcDateTime, ref _warnedAboutUnknownIdFormat, _logger);

    /// <summary>Decodes the creation time embedded in a Wolverine envelope id; null when the id does not look like one.</summary>
    public static TimeSpan? AgeFromEnvelopeId(Guid id, DateTime utcNow, ref bool warned, ILogger? logger = null)
    {
        var hex = id.ToString("N")[..16];
        var ticks = Convert.ToInt64(hex, 16);

        // Plausible window: after year 2000 and not more than a day in the future.
        var plausible = ticks > new DateTime(2000, 1, 1, 0, 0, 0, DateTimeKind.Utc).Ticks
            && ticks < utcNow.AddDays(1).Ticks;

        if (!plausible)
        {
            if (!warned)
            {
                warned = true;
                logger?.LogWarning("The oldest outbox envelope id does not carry a creation time; the oldest-message age is unknown and only the row and size limits apply.");
            }

            return null;
        }

        var age = utcNow - new DateTime(ticks, DateTimeKind.Utc);
        return age < TimeSpan.Zero ? TimeSpan.Zero : age;
    }
}
