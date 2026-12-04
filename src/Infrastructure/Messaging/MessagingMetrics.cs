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

    public static readonly Histogram<double> OperationDuration =
        Meter.CreateHistogram<double>("ldap_operation_duration_seconds", "s", "Directory call plus confirmation, per operation and outcome.");
    public static readonly Histogram<double> TimeToConfirm =
        Meter.CreateHistogram<double>("ldap_intent_time_to_confirm_seconds", "s", "From intent creation to confirmation.");

    public static double ElapsedSeconds(long fromTimestamp) =>
        fromTimestamp == 0 ? 0 : Stopwatch.GetElapsedTime(fromTimestamp).TotalSeconds;
}
