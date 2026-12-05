using Bitai.LDAPGateway.Domain.Events;
using Bitai.LDAPGateway.Infrastructure.Messaging.Events;
using Npgsql;
using Wolverine.Persistence.Durability;
using Wolverine.RDBMS;
using Wolverine.Runtime;

namespace Bitai.LDAPGateway.Infrastructure.Messaging.Intents;

/// <summary>
/// Closes an intent as confirmed and writes its event to the Wolverine outbox in <b>one</b> PostgreSQL transaction
/// (spike S1). Shared by the request handler (first-hand evidence) and the reconciler (recovery).
/// </summary>
public sealed class IntentConfirmer
{
    private readonly NpgsqlDataSource _dataSource;
    private readonly IWolverineRuntime _runtime;

    public IntentConfirmer(NpgsqlDataSource dataSource, IWolverineRuntime runtime)
    {
        _dataSource = dataSource;
        _runtime = runtime;
    }

    /// <param name="configureUpdate">
    /// Fills the UPDATE that closes the intent (text and parameters). It decides who may confirm and from which status;
    /// the event is enqueued only when it affects exactly one row.
    /// </param>
    /// <returns>The pending relay when the event was enqueued; null when the intent was already closed.</returns>
    public async Task<PendingRelay?> ConfirmAsync(
        AccountDomainEvent domainEvent,
        AccountEventEnvelopeContext context,
        Action<NpgsqlCommand> configureUpdate,
        int commandTimeoutSeconds,
        CancellationToken cancellationToken)
    {
        var (integrationEvent, routingKey) = AccountIntegrationEventMapper.Map(domainEvent, context);

        await using var connection = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);

        await using var update = new NpgsqlCommand { Connection = connection, Transaction = transaction, CommandTimeout = commandTimeoutSeconds };
        configureUpdate(update);

        MessageContext? messageContext = null;

        if (await update.ExecuteNonQueryAsync(cancellationToken) == 1)
        {
            // A fresh context: it must not inherit the envelope of the request being handled.
            messageContext = new MessageContext(_runtime);
            await messageContext.EnlistInOutboxAsync(new DatabaseEnvelopeTransaction((IMessageDatabase)_runtime.Storage, transaction));
            await messageContext.BroadcastToTopicAsync(routingKey, integrationEvent);
        }

        await transaction.CommitAsync(cancellationToken);

        return messageContext is null ? null : new PendingRelay(messageContext);
    }
}

/// <summary>An event already durable in the outbox that can be relayed to the broker right away.</summary>
public sealed class PendingRelay
{
    private readonly MessageContext _context;

    internal PendingRelay(MessageContext context) => _context = context;

    /// <summary>Throws when the broker is down: the event stays in the outbox and Wolverine retries it.</summary>
    public Task FlushAsync() => _context.FlushOutgoingMessagesAsync();
}
