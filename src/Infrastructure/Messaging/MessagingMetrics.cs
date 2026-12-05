using System.Diagnostics;
using System.Diagnostics.Metrics;

namespace Bitai.LDAPGateway.Infrastructure.Messaging;

/// <summary>Custom metrics of the account-event feature. Account identifiers are never used as tags.</summary>
public static class MessagingMetrics
{
    public const string MeterName = "Bitai.LDAPGateway.Messaging";

    public static readonly Meter Meter = new(MeterName);

    public static readonly Counter<long> IntentsStarted =
        Meter.CreateCounter<long>("ldap_intents_started", description: "Intents recorded before a directory call.");
    public static readonly Counter<long> IntentsConfirmed =
        Meter.CreateCounter<long>("ldap_intents_confirmed", description: "Intents confirmed together with their event.");
    public static readonly Counter<long> IntentsFailed =
        Meter.CreateCounter<long>("ldap_intents_failed", description: "Intents closed because the directory reported an error.");
    public static readonly Counter<long> IntentConfirmFailures =
        Meter.CreateCounter<long>("ldap_intent_confirm_failures", description: "Directory change succeeded but the intent could not be confirmed; it stays pending.");
    public static readonly Counter<long> CircuitBreakerRejections =
        Meter.CreateCounter<long>("outbox_circuit_breaker_rejections", description: "Mutations rejected with 503 because the outbox backlog is over its limit.");
    public static readonly Counter<long> MessageStoreUnavailable =
        Meter.CreateCounter<long>("message_store_unavailable", description: "Mutations rejected with 503 because PostgreSQL could not record the intent.");
    public static readonly Counter<long> PublishFlushFailures =
        Meter.CreateCounter<long>("rabbitmq_publish_failures", description: "Immediate relay of a committed event failed; the outbox keeps it and retries.");

    public static readonly Counter<long> IntentsMissingOnConfirm =
        Meter.CreateCounter<long>("ldap_intents_missing_on_confirm", description: "A directory change completed but its intent had been deleted, so its event was lost. Alert.");
    public static readonly Counter<long> ReconcilerPicked =
        Meter.CreateCounter<long>("reconciler_picked_count", description: "Open intents taken by a reconciler.");
    public static readonly Counter<long> ReconcilerConfirmed =
        Meter.CreateCounter<long>("reconciler_confirmed", description: "Orphan intents confirmed and published (tag ambiguous=true when the evidence was not conclusive).");
    public static readonly Counter<long> ReconcilerAbandoned =
        Meter.CreateCounter<long>("reconciler_abandoned", description: "Orphan intents closed without an event because the directory shows the operation did not happen. Needs review.");
    public static readonly Counter<long> ReconcilerRetries =
        Meter.CreateCounter<long>("reconciler_retries", description: "Checks postponed because the directory could not answer.");
    public static readonly Counter<long> ReconcilerStuck =
        Meter.CreateCounter<long>("reconciler_attempts_exceeded", description: "Intents that reached the attempt threshold without being resolved. Alert.");
    public static readonly Counter<long> ReconcilerErrors =
        Meter.CreateCounter<long>("reconciler_errors", description: "Reconciliation cycles or intents that failed unexpectedly.");
    public static readonly Counter<long> IntentsPurged =
        Meter.CreateCounter<long>("ldap_intents_purged", description: "Closed intents deleted by the retention job.");
    public static readonly Counter<long> HeartbeatFailures =
        Meter.CreateCounter<long>("ldap_intent_heartbeat_failures", description: "Lease renewals that failed while a directory call was running (the call is never affected).");

    public static readonly Histogram<double> ReconcilerCycleDuration =
        Meter.CreateHistogram<double>("reconciler_cycle_duration_seconds", "s", "Duration of one reconciliation cycle.");

    public static readonly Histogram<double> OperationDuration =
        Meter.CreateHistogram<double>("ldap_operation_duration_seconds", "s", "Directory call plus confirmation, per operation and outcome.");
    public static readonly Histogram<double> TimeToConfirm =
        Meter.CreateHistogram<double>("ldap_intent_time_to_confirm_seconds", "s", "From intent creation to confirmation.");

    public static double ElapsedSeconds(long fromTimestamp) =>
        fromTimestamp == 0 ? 0 : Stopwatch.GetElapsedTime(fromTimestamp).TotalSeconds;
}
