using Microsoft.Extensions.Hosting;

namespace Bitai.LDAPGateway.Infrastructure.Messaging.Health;

/// <summary>Observable gauges over the cached backlog snapshot (no query runs when a gauge is read).</summary>
public sealed class MessagingGauges : IHostedService
{
    private readonly IOutboxBacklog _backlog;

    public MessagingGauges(IOutboxBacklog backlog) => _backlog = backlog;

    public Task StartAsync(CancellationToken cancellationToken)
    {
        MessagingMetrics.Meter.CreateObservableGauge("outbox_pending_messages", () => _backlog.Snapshot.Rows, description: "Events waiting in the Outbox.");
        MessagingMetrics.Meter.CreateObservableGauge("outbox_oldest_message_age", () => _backlog.Snapshot.OldestAge?.TotalSeconds ?? 0, "s", "Age of the oldest event waiting in the Outbox.");
        MessagingMetrics.Meter.CreateObservableGauge("outbox_size_bytes", () => _backlog.Snapshot.SizeBytes, "By", "Outbox table size including indexes.");
        MessagingMetrics.Meter.CreateObservableGauge("outbox_max_attempts", () => _backlog.Snapshot.MaxAttempts, description: "Highest send-attempt count in the Outbox (stuck signal).");
        MessagingMetrics.Meter.CreateObservableGauge("ldap_intents_pending", () => _backlog.Snapshot.OpenIntents, description: "Intents in Pending or Processing.");
        MessagingMetrics.Meter.CreateObservableGauge("ldap_intents_orphaned", () => _backlog.Snapshot.OrphanedIntents, description: "Open intents whose lease expired more than 2 minutes ago.");
        MessagingMetrics.Meter.CreateObservableGauge("ldap_intents_stuck", () => _backlog.Snapshot.StuckIntents, description: "Open intents the reconciler has tried at least AlertAfterAttempts times without resolving. Returns to 0 when they are recovered.");
        MessagingMetrics.Meter.CreateObservableGauge("outbox_circuit_breaker_open", () => _backlog.Snapshot.CircuitBreakerOpen ? 1 : 0, description: "1 while mutations are rejected because of the backlog.");
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
