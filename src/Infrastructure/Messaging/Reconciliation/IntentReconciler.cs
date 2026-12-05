using System.Diagnostics;
using System.Text.Json;
using Bitai.LDAPGateway.Application.Common.Interfaces;
using Bitai.LDAPGateway.Domain.Enums;
using Bitai.LDAPGateway.Infrastructure.Messaging.Events;
using Bitai.LDAPGateway.Infrastructure.Messaging.Intents;
using Bitai.LDAPGateway.Infrastructure.Messaging.Options;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;
using NpgsqlTypes;

namespace Bitai.LDAPGateway.Infrastructure.Messaging.Reconciliation;

/// <summary>
/// Recovers the events of operations whose outcome is unknown (the process died between the directory call and the
/// confirmation) and deletes closed intents after the retention period.
/// </summary>
/// <remarks>
/// Every gateway instance runs one. Exclusion is by lease: a cycle claims a batch of intents with
/// <c>FOR UPDATE SKIP LOCKED</c> and a new lease token, and every later write of the cycle is fenced by that token, so
/// two reconcilers never confirm the same intent. A handler that finishes later still wins (first-hand evidence).
/// All lease comparisons use the database clock.
/// </remarks>
public sealed class IntentReconciler : BackgroundService
{
    private readonly NpgsqlDataSource _dataSource;
    private readonly IntentConfirmer _confirmer;
    private readonly IServiceScopeFactory _scopes;
    private readonly MessageStoreOptions _options;
    private readonly ILogger<IntentReconciler> _logger;
    private readonly string _owner = $"reconciler:{AccountEventEnvelopeContext.PublisherInstance}";

    public IntentReconciler(
        NpgsqlDataSource dataSource,
        IntentConfirmer confirmer,
        IServiceScopeFactory scopes,
        IOptions<MessageStoreOptions> options,
        ILogger<IntentReconciler> logger)
    {
        _dataSource = dataSource;
        _confirmer = confirmer;
        _scopes = scopes;
        _options = options.Value;
        _logger = logger;
    }

    // Identifier validated and quoted by SqlIdentifier; every value in the statements is a parameter.
    private string Table => SqlIdentifier.Qualify(_options.Schema, IntentSchema.TableName);
    private ReconcilerOptions Settings => _options.Reconciler;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var idle = Settings.PollInterval;
        var nextPurge = DateTime.UtcNow; // first purge right after start

        // Let the host finish starting (schema, Wolverine) before the first cycle.
        await Task.Delay(TimeSpan.FromSeconds(2), stoppingToken).ConfigureAwait(false);

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var picked = await ReconcileBatchAsync(stoppingToken);
                idle = picked > 0 ? Settings.PollInterval : TimeSpan.FromTicks(Math.Min(idle.Ticks * 2, Settings.MaxIdleInterval.Ticks));

                if (DateTime.UtcNow >= nextPurge)
                {
                    await PurgeClosedIntentsAsync(stoppingToken);
                    nextPurge = DateTime.UtcNow + Settings.RetentionInterval;
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                MessagingMetrics.ReconcilerErrors.Add(1);
                _logger.LogError(ex, "Reconciliation cycle failed; it will be retried.");
                idle = Settings.PollInterval;
            }

            await Task.Delay(idle, stoppingToken).ConfigureAwait(false);
        }
    }

    /// <summary>Runs one cycle. Returns the number of intents it took.</summary>
    public async Task<int> ReconcileBatchAsync(CancellationToken cancellationToken)
    {
        var started = Stopwatch.GetTimestamp();
        var batch = await ClaimBatchAsync(cancellationToken);

        try
        {
            if (batch.Count == 0) return 0;

            MessagingMetrics.ReconcilerPicked.Add(batch.Count);

            await using var scope = _scopes.CreateAsyncScope();
            var probe = scope.ServiceProvider.GetRequiredService<IAccountStateProbe>();
            var cache = scope.ServiceProvider.GetService<IProfileCacheInvalidator>();

            foreach (var intent in batch)
            {
                cancellationToken.ThrowIfCancellationRequested();

                try
                {
                    // The batch is claimed in one statement but checked one intent at a time: the lease granted at claim
                    // time may be spent by the time this intent's turn comes. Renew it just before the work.
                    if (!await RenewLeaseAsync(intent, cancellationToken))
                    {
                        _logger.LogInformation("Intent {EventId} was taken over or closed before its turn; skipped.", intent.EventId);
                        continue;
                    }

                    await ReconcileAsync(intent, probe, cache, cancellationToken);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    // The reconciler lease expires and the intent is looked at again.
                    MessagingMetrics.ReconcilerErrors.Add(1);
                    _logger.LogError(ex, "Reconciling intent {EventId} failed; it will be retried when its lease expires.", intent.EventId);
                }
            }

            return batch.Count;
        }
        finally
        {
            MessagingMetrics.ReconcilerCycleDuration.Record(Stopwatch.GetElapsedTime(started).TotalSeconds);
        }
    }

    /// <summary>Extends the reconciler's own lease; false when the intent is no longer held by this token (fenced).</summary>
    private async Task<bool> RenewLeaseAsync(IntentRecord intent, CancellationToken cancellationToken)
    {
        await using var command = _dataSource.CreateCommand($"""
            update {Table} set lease_until_utc = now() + make_interval(secs => @leaseSeconds)
             where event_id = @eventId and lease_token = @leaseToken and status = 'Processing'
            """);
        command.CommandTimeout = _options.CommandTimeoutSeconds;
        command.Parameters.AddWithValue("leaseSeconds", Settings.Lease.TotalSeconds);
        command.Parameters.AddWithValue("eventId", intent.EventId);
        command.Parameters.AddWithValue("leaseToken", intent.LeaseToken);

        return await command.ExecuteNonQueryAsync(cancellationToken) == 1;
    }

    private async Task ReconcileAsync(IntentRecord intent, IAccountStateProbe probe, IProfileCacheInvalidator? cache, CancellationToken cancellationToken)
    {
        AccountProbeResult? observed = null;

        if (ReconciliationRules.NeedsDirectoryCheck(intent.Operation))
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(Settings.DirectoryTimeoutSeconds));

            try
            {
                observed = await probe.ProbeAsync(intent.Profile, intent.Catalog, intent.IdentifierAttribute, intent.Identifier, timeout.Token);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                observed = AccountProbeResult.Unknown; // the directory is too slow: treated as unreachable
            }
        }

        var decision = ReconciliationRules.Decide(intent, observed, new ReconciliationTolerances(Settings.CreateClockSkew, Settings.CreateAmbiguousWindow));

        switch (decision.Action)
        {
            case ReconciliationAction.Confirm:
                await ConfirmAsync(intent, decision, cache, cancellationToken);
                break;
            case ReconciliationAction.Abandon:
                await AbandonAsync(intent, decision, cancellationToken);
                break;
            default:
                await PostponeAsync(intent, cancellationToken);
                break;
        }
    }

    private async Task ConfirmAsync(IntentRecord intent, ReconciliationDecision decision, IProfileCacheInvalidator? cache, CancellationToken cancellationToken)
    {
        var occurred = decision.OccurredUtc ?? DateTime.UtcNow;
        var domainEvent = ReconciliationRules.BuildEvent(intent, occurred);
        var envelope = new AccountEventEnvelopeContext(
            CorrelationId: intent.EventId.ToString(),
            TraceParent: null,
            Origin: AccountIntegrationEvent.OriginReconciled,
            Verified: decision.Verified);

        // The cache invalidation that died with the original request. It must happen BEFORE the event is committed to the
        // outbox: once committed, Wolverine may relay it at any moment and a consumer reacting to it would read a stale
        // entry. Invalidating twice (a retry after a crash, or losing the race below) is harmless. A password change
        // cannot alter a cached read.
        if (cache is not null && intent.Operation != AccountOperations.SetPassword)
        {
            await cache.InvalidateProfileAsync(intent.Operation, intent.Profile);
        }

        // Fenced: only the reconciler that still holds the lease may confirm, and only from Processing.
        var relay = await _confirmer.ConfirmAsync(domainEvent, envelope, update =>
        {
            update.CommandText = $"""
                update {Table}
                   set status = 'Confirmed', ambiguous = @ambiguous, confirmed_utc = now()
                 where event_id = @eventId and lease_token = @leaseToken and status = 'Processing'
                """;
            update.Parameters.AddWithValue("ambiguous", decision.Ambiguous);
            update.Parameters.AddWithValue("eventId", intent.EventId);
            update.Parameters.AddWithValue("leaseToken", intent.LeaseToken);
        }, _options.CommandTimeoutSeconds, cancellationToken);

        if (relay is null)
        {
            _logger.LogInformation("Intent {EventId} was closed by someone else while it was being reconciled; nothing to publish.", intent.EventId);
            return;
        }

        MessagingMetrics.ReconcilerConfirmed.Add(1,
            new KeyValuePair<string, object?>("operation", intent.Operation),
            new KeyValuePair<string, object?>("ambiguous", decision.Ambiguous));
        _logger.LogWarning(
            "Recovered the event of {Operation} intent {EventId} (profile {Profile}); ambiguous={Ambiguous}. {Reason}",
            intent.Operation, intent.EventId, intent.Profile, decision.Ambiguous, decision.Reason);

        try
        {
            await relay.FlushAsync();
        }
        catch (Exception ex)
        {
            MessagingMetrics.PublishFlushFailures.Add(1);
            _logger.LogWarning(ex, "Recovered event {EventId} is stored in the outbox; the immediate relay failed and will be retried.", intent.EventId);
        }
    }

    private async Task AbandonAsync(IntentRecord intent, ReconciliationDecision decision, CancellationToken cancellationToken)
    {
        // last_attempt_utc doubles as the closing time of an abandoned intent (the other closed states have their own
        // timestamp): retention counts from it, so the row stays for review for the whole retention period.
        await using var command = _dataSource.CreateCommand($"""
            update {Table} set status = 'Abandoned', ambiguous = false, last_attempt_utc = now()
             where event_id = @eventId and lease_token = @leaseToken and status = 'Processing'
            """);
        command.CommandTimeout = _options.CommandTimeoutSeconds;
        command.Parameters.AddWithValue("eventId", intent.EventId);
        command.Parameters.AddWithValue("leaseToken", intent.LeaseToken);

        if (await command.ExecuteNonQueryAsync(cancellationToken) == 1)
        {
            MessagingMetrics.ReconcilerAbandoned.Add(1, new KeyValuePair<string, object?>("operation", intent.Operation));
            // No event: a person decides. A handler that finishes later can still confirm it (first-hand evidence).
            _logger.LogError(
                "Intent {EventId} ({Operation}, profile {Profile}) was abandoned without an event: {Reason} Review it.",
                intent.EventId, intent.Operation, intent.Profile, decision.Reason);
        }
    }

    private async Task PostponeAsync(IntentRecord intent, CancellationToken cancellationToken)
    {
        // Exponential backoff expressed as the lease: the intent is eligible again when it expires.
        var seconds = Math.Min(Settings.MaxRetryDelay.TotalSeconds, 10 * Math.Pow(2, Math.Min(intent.AttemptCount - 1, 20)));

        await using var command = _dataSource.CreateCommand($"""
            update {Table} set lease_until_utc = now() + make_interval(secs => @seconds)
             where event_id = @eventId and lease_token = @leaseToken and status = 'Processing'
            """);
        command.CommandTimeout = _options.CommandTimeoutSeconds;
        command.Parameters.AddWithValue("seconds", seconds);
        command.Parameters.AddWithValue("eventId", intent.EventId);
        command.Parameters.AddWithValue("leaseToken", intent.LeaseToken);
        await command.ExecuteNonQueryAsync(cancellationToken);

        MessagingMetrics.ReconcilerRetries.Add(1, new KeyValuePair<string, object?>("operation", intent.Operation));

        if (intent.AttemptCount >= Settings.AlertAfterAttempts)
        {
            MessagingMetrics.ReconcilerStuck.Add(1, new KeyValuePair<string, object?>("operation", intent.Operation));
            _logger.LogError(
                "Intent {EventId} ({Operation}, profile {Profile}) could not be reconciled after {Attempts} attempts; the directory does not answer.",
                intent.EventId, intent.Operation, intent.Profile, intent.AttemptCount);
        }
    }

    private async Task<List<IntentRecord>> ClaimBatchAsync(CancellationToken cancellationToken)
    {
        // A handler's open intent is an orphan only OrphanAge after its lease ended (the handler renews it while it
        // works). A reconciler's own lease (Processing) is recoverable as soon as it expires.
        await using var command = _dataSource.CreateCommand($"""
            update {Table} as t
               set status = 'Processing', lease_token = gen_random_uuid(), lease_owner = @owner,
                   lease_until_utc = now() + make_interval(secs => @leaseSeconds),
                   attempt_count = t.attempt_count + 1, last_attempt_utc = now()
              from (select event_id from {Table}
                     where (status = 'Pending' and lease_until_utc + make_interval(secs => @orphanSeconds) < now())
                        or (status = 'Processing' and lease_until_utc < now())
                     order by created_utc asc
                     limit @batch
                       for update skip locked) as c
             where t.event_id = c.event_id
            returning t.event_id, t.operation, t.profile, t.catalog, t.identifier_attribute, t.identifier,
                      t.previous_state::text, t.event_payload::text, t.created_utc, t.lease_token, t.attempt_count
            """);
        command.CommandTimeout = _options.CommandTimeoutSeconds;
        command.Parameters.AddWithValue("owner", _owner);
        command.Parameters.AddWithValue("leaseSeconds", Settings.Lease.TotalSeconds);
        command.Parameters.AddWithValue("orphanSeconds", Settings.OrphanAge.TotalSeconds);
        command.Parameters.AddWithValue("batch", Settings.BatchSize);

        var batch = new List<IntentRecord>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);

        while (await reader.ReadAsync(cancellationToken))
        {
            batch.Add(new IntentRecord(
                reader.GetGuid(0),
                reader.GetString(1),
                reader.GetString(2),
                Enum.Parse<CatalogType>(reader.GetString(3)),
                Enum.Parse<LdapIdentifierAttribute>(reader.GetString(4)),
                reader.GetString(5),
                AccountStateSnapshot.FromJson(reader.IsDBNull(6) ? null : reader.GetString(6)),
                JsonSerializer.Deserialize<AccountEventDetails>(reader.GetString(7)) ?? new AccountEventDetails(),
                reader.GetFieldValue<DateTime>(8),
                reader.GetGuid(9),
                reader.GetInt32(10)));
        }

        // RETURNING does not guarantee an order; the oldest operation is reconciled first.
        batch.Sort((a, b) => a.CreatedUtc.CompareTo(b.CreatedUtc));
        return batch;
    }

    /// <summary>
    /// Deletes closed intents older than the retention period, counted from when they were closed (an abandoned intent from the
    /// reconciler's last attempt, not from its creation), so a slow handler can still record its late confirmation.
    /// Open intents are never touched.
    /// </summary>
    public async Task<int> PurgeClosedIntentsAsync(CancellationToken cancellationToken)
    {
        var total = 0;

        while (true)
        {
            await using var command = _dataSource.CreateCommand($"""
                delete from {Table}
                 where event_id in (
                        select event_id from {Table}
                         where status in ('Confirmed','Failed','Abandoned')
                           and coalesce(confirmed_utc, ldap_completed_utc, last_attempt_utc, created_utc) < now() - make_interval(secs => @retentionSeconds)
                         limit 1000)
                """);
            command.CommandTimeout = Math.Max(_options.CommandTimeoutSeconds, 30);
            command.Parameters.AddWithValue("retentionSeconds", Settings.Retention.TotalSeconds);

            var deleted = await command.ExecuteNonQueryAsync(cancellationToken);
            total += deleted;

            if (deleted < 1000) break;
        }

        if (total > 0)
        {
            MessagingMetrics.IntentsPurged.Add(total);
            _logger.LogInformation("Retention deleted {Count} closed intents older than {Retention}.", total, Settings.Retention);
        }

        return total;
    }
}
