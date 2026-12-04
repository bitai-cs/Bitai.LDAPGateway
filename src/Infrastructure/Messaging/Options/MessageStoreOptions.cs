namespace Bitai.LDAPGateway.Infrastructure.Messaging.Options;

/// <summary>PostgreSQL message store: operation intents, Wolverine outbox and the backlog circuit breaker.</summary>
public sealed class MessageStoreOptions
{
    public const string SectionName = "MessageStore";

    /// <summary>Npgsql connection string. Supply it through a secret store; use a dedicated least-privilege user.</summary>
    public string? ConnectionString { get; set; }

    /// <summary>Schema of the intent table (lower-case identifier; it is interpolated into SQL, so it is validated).</summary>
    public string Schema { get; set; } = "ldapgateway";

    /// <summary>Schema of the Wolverine outbox/inbox tables.</summary>
    public string WolverineSchema { get; set; } = "wolverine";

    /// <summary>Lease granted to the instance that runs the directory call (the reconciler takes over after it expires).</summary>
    public TimeSpan IntentLease { get; set; } = TimeSpan.FromSeconds(60);

    /// <summary>
    /// Creates the intent table at startup. Set it to false where the application user cannot run DDL and apply
    /// docs/messaging/schema.sql beforehand.
    /// </summary>
    public bool ApplySchemaOnStartup { get; set; } = true;

    /// <summary>Seconds an intent insert may wait for PostgreSQL before the request fails with 503.</summary>
    public int CommandTimeoutSeconds { get; set; } = 5;

    public OutboxLimitsOptions CircuitBreaker { get; set; } = new();
    public OutboxHealthThresholds Health { get; set; } = new();
    public WolverineDurabilityOptions Durability { get; set; } = new();

    public override string ToString() =>
        $"MessageStore {{ ConnectionString = ***, Schema = {Schema}, WolverineSchema = {WolverineSchema}, IntentLease = {IntentLease} }}";
}

/// <summary>
/// Backlog limits that make mutations fail fast (503) before the intent insert and the directory call.
/// Initial values come from spike S4 (100,000 events drained in about 83 s with the tuned durability settings).
/// </summary>
public sealed class OutboxLimitsOptions
{
    public bool Enabled { get; set; } = true;
    public long MaxRows { get; set; } = 250_000;
    public long MaxSizeMegabytes { get; set; } = 500;
    public TimeSpan MaxOldestAge { get; set; } = TimeSpan.FromMinutes(60);

    /// <summary>The breaker closes again only when every measure is below this fraction of its limit (hysteresis).</summary>
    public double RecoveryRatio { get; set; } = 0.5;

    /// <summary>How often the backlog is measured. Requests read the cached state, they never query PostgreSQL for it.</summary>
    public TimeSpan RefreshInterval { get; set; } = TimeSpan.FromSeconds(5);
}

/// <summary>Thresholds reported by /health/messaging (alerts are configured in the monitoring system).</summary>
public sealed class OutboxHealthThresholds
{
    public long DegradedRows { get; set; } = 10_000;
    public long UnhealthyRows { get; set; } = 50_000;
    public TimeSpan DegradedOldestAge { get; set; } = TimeSpan.FromMinutes(5);
    public TimeSpan UnhealthyOldestAge { get; set; } = TimeSpan.FromMinutes(15);
}

/// <summary>
/// Wolverine durability settings. The defaults of Wolverine drain a backlog at about 19 events/s after a restart;
/// these values reach about 1,200 events/s (spike S4).
/// </summary>
public sealed class WolverineDurabilityOptions
{
    public int RecoveryBatchSize { get; set; } = 5000;
    public int StoreOutgoingBatchSize { get; set; } = 1000;
    public TimeSpan ScheduledJobPollingTime { get; set; } = TimeSpan.FromSeconds(1);
}
