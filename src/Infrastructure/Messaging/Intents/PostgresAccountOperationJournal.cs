using System.Diagnostics;
using System.Text.Json;
using Bitai.LDAPGateway.Application.Common.Exceptions;
using Bitai.LDAPGateway.Application.Common.Interfaces;
using Bitai.LDAPGateway.Domain.Events;
using Bitai.LDAPGateway.Infrastructure.Messaging.Events;
using Bitai.LDAPGateway.Infrastructure.Messaging.Health;
using Bitai.LDAPGateway.Infrastructure.Messaging.Options;
using Bitai.LDAPGateway.Infrastructure.Messaging.Reconciliation;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;
using NpgsqlTypes;

namespace Bitai.LDAPGateway.Infrastructure.Messaging.Intents;

/// <summary>
/// Records account mutations in PostgreSQL and confirms them together with their event.
/// </summary>
/// <remarks>
/// The intent row and the Wolverine outbox row are written in <b>one</b> PostgreSQL transaction (spike S1: the
/// transaction is shared with <c>EnlistInOutboxAsync(new DatabaseEnvelopeTransaction(...))</c>); once it commits the
/// event survives any outage of this service or of the broker and Wolverine relays it at-least-once.
/// </remarks>
public sealed class PostgresAccountOperationJournal : IAccountOperationJournal
{
    private static readonly TimeSpan RetryAfterWhenStoreIsDown = TimeSpan.FromSeconds(30);

    private readonly NpgsqlDataSource _dataSource;
    private readonly IntentConfirmer _confirmer;
    private readonly IAccountStateProbe _probe;
    private readonly IOutboxCircuitBreaker _circuitBreaker;
    private readonly MessageStoreOptions _options;
    private readonly ILogger<PostgresAccountOperationJournal> _logger;

    public PostgresAccountOperationJournal(
        NpgsqlDataSource dataSource,
        IntentConfirmer confirmer,
        IAccountStateProbe probe,
        IOutboxCircuitBreaker circuitBreaker,
        IOptions<MessageStoreOptions> options,
        ILogger<PostgresAccountOperationJournal> logger)
    {
        _dataSource = dataSource;
        _confirmer = confirmer;
        _probe = probe;
        _circuitBreaker = circuitBreaker;
        _options = options.Value;
        _logger = logger;
    }

    // Identifier validated and quoted by SqlIdentifier; every value in the statements is a parameter.
    private string Table => SqlIdentifier.Qualify(_options.Schema, IntentSchema.TableName);

    public async Task<AccountOperationTicket> BeginAsync(AccountOperationStart start, CancellationToken cancellationToken)
    {
        // Proactive circuit breaker: reject before recording anything and before touching the directory.
        _circuitBreaker.ThrowIfOpen();

        var createdTimestamp = Stopwatch.GetTimestamp();
        var previousState = await CapturePreviousStateAsync(start, cancellationToken);
        var eventId = Guid.NewGuid();
        var leaseToken = Guid.NewGuid();

        try
        {
            await using var command = _dataSource.CreateCommand($"""
                insert into {Table}
                    (event_id, operation, profile, catalog, identifier_attribute, identifier, event_payload, previous_state,
                     status, lease_token, lease_owner, lease_until_utc)
                values
                    (@eventId, @operation, @profile, @catalog, @identifierAttribute, @identifier, @payload, @previousState,
                     'Pending', @leaseToken, @leaseOwner, now() + make_interval(secs => @leaseSeconds))
                """);

            command.CommandTimeout = _options.CommandTimeoutSeconds;
            command.Parameters.AddWithValue("eventId", eventId);
            command.Parameters.AddWithValue("operation", start.Operation);
            command.Parameters.AddWithValue("profile", start.ServerProfile);
            command.Parameters.AddWithValue("catalog", start.CatalogType.ToString());
            command.Parameters.AddWithValue("identifierAttribute", start.IdentifierAttribute.ToString());
            command.Parameters.AddWithValue("identifier", start.Identifier);
            command.Parameters.Add(new NpgsqlParameter("payload", NpgsqlDbType.Jsonb) { Value = JsonSerializer.Serialize(start.Details) });
            command.Parameters.Add(new NpgsqlParameter("previousState", NpgsqlDbType.Jsonb) { Value = previousState is null ? DBNull.Value : previousState.ToJson() });
            command.Parameters.AddWithValue("leaseToken", leaseToken);
            command.Parameters.AddWithValue("leaseOwner", $"handler:{AccountEventEnvelopeContext.PublisherInstance}");
            command.Parameters.AddWithValue("leaseSeconds", _options.IntentLease.TotalSeconds);

            await command.ExecuteNonQueryAsync(cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            // Nothing is recorded, so the directory must not be called: the client can retry safely.
            MessagingMetrics.MessageStoreUnavailable.Add(1, new KeyValuePair<string, object?>("operation", start.Operation));
            _logger.LogError(ex, "Could not record the intent of {Operation}; the directory was not called.", start.Operation);

            throw new MessagingUnavailableException(
                "Account changes are temporarily unavailable: the message store cannot record the operation.",
                RetryAfterWhenStoreIsDown,
                ex);
        }

        MessagingMetrics.IntentsStarted.Add(1, new KeyValuePair<string, object?>("operation", start.Operation));
        return new AccountOperationTicket(eventId, leaseToken, createdTimestamp, Stopwatch.GetTimestamp());
    }

    public async Task CompleteAsync(AccountOperationTicket ticket, AccountDomainEvent domainEvent, CancellationToken cancellationToken)
    {
        var activity = Activity.Current;
        var context = new AccountEventEnvelopeContext(
            CorrelationId: activity?.TraceId.ToString() is { } traceId && traceId != "00000000000000000000000000000000" ? traceId : ticket.EventId.ToString(),
            TraceParent: activity?.IdFormat == ActivityIdFormat.W3C ? activity.Id : null);

        var (integrationEvent, routingKey) = AccountIntegrationEventMapper.Map(domainEvent, context);

        PendingRelay? relay;

        try
        {
            // First-hand evidence wins: the handler may confirm from Pending, Processing or Abandoned.
            relay = await _confirmer.ConfirmAsync(domainEvent, context, update =>
            {
                update.CommandText = $"""
                    update {Table}
                       set status = 'Confirmed', ambiguous = false, confirmed_utc = now(), ldap_completed_utc = @completed
                     where event_id = @eventId and status in ('Pending','Processing','Abandoned')
                    """;
                update.Parameters.AddWithValue("eventId", ticket.EventId);
                update.Parameters.Add(new NpgsqlParameter("completed", NpgsqlDbType.TimestampTz) { Value = DateTime.SpecifyKind(domainEvent.OccurredOnUtc, DateTimeKind.Utc) });
            }, _options.CommandTimeoutSeconds, cancellationToken);

            if (relay is null)
            {
                await LogWhyNothingWasEnqueuedAsync(ticket, cancellationToken);
            }
        }
        catch (Exception ex)
        {
            // The directory change already happened. The intent stays Pending so the reconciler can recover the event;
            // the request must not fail because bookkeeping did.
            MessagingMetrics.IntentConfirmFailures.Add(1, new KeyValuePair<string, object?>("operation", domainEvent.GetType().Name));
            _logger.LogError(ex, "Directory change succeeded but intent {EventId} could not be confirmed; it stays pending for reconciliation.", ticket.EventId);
            return;
        }

        MessagingMetrics.IntentsConfirmed.Add(1, new KeyValuePair<string, object?>("operation", domainEvent.GetType().Name));
        MessagingMetrics.OperationDuration.Record(MessagingMetrics.ElapsedSeconds(ticket.DirectoryStartedTimestamp),
            new KeyValuePair<string, object?>("operation", domainEvent.GetType().Name), new KeyValuePair<string, object?>("outcome", "success"));
        MessagingMetrics.TimeToConfirm.Record(MessagingMetrics.ElapsedSeconds(ticket.CreatedTimestamp));

        if (relay is not null)
        {
            try
            {
                // Immediate relay. If the broker is down this throws: the event is already durable in the outbox.
                await relay.FlushAsync();
            }
            catch (Exception ex)
            {
                MessagingMetrics.PublishFlushFailures.Add(1);
                _logger.LogWarning(ex, "Event {EventId} is stored in the outbox; the immediate relay failed and will be retried.", ticket.EventId);
            }
        }
    }

    public async Task FailAsync(AccountOperationTicket ticket, CancellationToken cancellationToken)
    {
        try
        {
            await using var command = _dataSource.CreateCommand($"""
                update {Table} set status = 'Failed', ldap_completed_utc = now()
                 where event_id = @eventId and status in ('Pending','Processing')
                """);
            command.CommandTimeout = _options.CommandTimeoutSeconds;
            command.Parameters.AddWithValue("eventId", ticket.EventId);
            await command.ExecuteNonQueryAsync(cancellationToken);

            MessagingMetrics.IntentsFailed.Add(1);
            MessagingMetrics.OperationDuration.Record(MessagingMetrics.ElapsedSeconds(ticket.DirectoryStartedTimestamp),
                new KeyValuePair<string, object?>("outcome", "failure"));
        }
        catch (Exception ex)
        {
            // Harmless: a pending intent with no directory change is closed as Abandoned by the reconciler.
            _logger.LogWarning(ex, "Could not mark intent {EventId} as failed; it stays pending.", ticket.EventId);
        }
    }
    /// <summary>
    /// The confirmation matched no open intent. Usually the reconciler won the race (the event exists). If the row is gone
    /// the directory change has no event and nothing can recover it, which must be loud.
    /// </summary>
    private async Task LogWhyNothingWasEnqueuedAsync(AccountOperationTicket ticket, CancellationToken cancellationToken)
    {
        string? status = null;

        try
        {
            await using var command = _dataSource.CreateCommand($"select status from {Table} where event_id = @eventId");
            command.CommandTimeout = _options.CommandTimeoutSeconds;
            command.Parameters.AddWithValue("eventId", ticket.EventId);
            status = await command.ExecuteScalarAsync(cancellationToken) as string;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Intent {EventId} matched no open row and its state could not be read.", ticket.EventId);
            return;
        }

        if (status is null)
        {
            MessagingMetrics.IntentsMissingOnConfirm.Add(1);
            _logger.LogError("Intent {EventId} no longer exists, so the event of a completed directory change was NOT published. It was deleted by retention while the request was still running.", ticket.EventId);
        }
        else
        {
            // Already confirmed (the reconciler won the race): the event exists, do not enqueue it twice.
            _logger.LogInformation("Intent {EventId} was already {Status}; no event enqueued.", ticket.EventId, status);
        }
    }

    public IDisposable StartHeartbeat(AccountOperationTicket ticket)
    {
        var interval = _options.IntentLease / 3;
        var heartbeat = new LeaseHeartbeat(
            interval,
            token => RenewLeaseAsync(ticket, token),
            _logger,
            ticket.EventId);
        heartbeat.Start();
        return heartbeat;
    }

    private async Task RenewLeaseAsync(AccountOperationTicket ticket, CancellationToken cancellationToken)
    {
        // Fenced by the token: once a reconciler took the intent over, the handler's renewals simply stop matching.
        await using var command = _dataSource.CreateCommand($"""
            update {Table}
               set lease_until_utc = now() + make_interval(secs => @leaseSeconds)
             where event_id = @eventId and lease_token = @leaseToken and status in ('Pending','Processing')
            """);
        command.CommandTimeout = _options.CommandTimeoutSeconds;
        command.Parameters.AddWithValue("eventId", ticket.EventId);
        command.Parameters.AddWithValue("leaseToken", ticket.LeaseToken);
        command.Parameters.AddWithValue("leaseSeconds", _options.IntentLease.TotalSeconds);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>
    /// Best-effort read of the account before it is changed. It only improves how conclusive a later reconciliation is,
    /// so a slow or failing directory never blocks or fails the request: the state is simply not recorded.
    /// </summary>
    private async Task<AccountStateSnapshot?> CapturePreviousStateAsync(AccountOperationStart start, CancellationToken cancellationToken)
    {
        if (!AccountOperations.RecordsPreviousState(start.Operation)) return null;

        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(_options.Reconciler.DirectoryTimeoutSeconds));

            var probe = await _probe.ProbeAsync(start.ServerProfile, start.CatalogType, start.IdentifierAttribute, start.Identifier, timeout.Token);
            return AccountStateSnapshot.From(probe);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not record the previous state for {Operation}; a later reconciliation will be less conclusive.", start.Operation);
            return null;
        }
    }
}
