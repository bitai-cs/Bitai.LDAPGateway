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
    public ReconcilerOptions Reconciler { get; set; } = new();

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

/// <summary>
/// Recovery of operations whose outcome is unknown (the process died between the directory call and the confirmation)
/// and retention of closed intents. Every gateway instance runs it; exclusion is by lease, not by leader election.
/// </summary>
public sealed class ReconcilerOptions
{
    public bool Enabled { get; set; } = true;

    /// <summary>Intents taken per cycle, oldest first.</summary>
    public int BatchSize { get; set; } = 50;

    /// <summary>Wait between cycles while there is work.</summary>
    public TimeSpan PollInterval { get; set; } = TimeSpan.FromSeconds(15);

    /// <summary>Longest wait between cycles while nothing is eligible (the wait doubles from <see cref="PollInterval"/>).</summary>
    public TimeSpan MaxIdleInterval { get; set; } = TimeSpan.FromMinutes(1);

    /// <summary>Lease a reconciler holds on an intent while it checks the directory.</summary>
    public TimeSpan Lease { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// How long past the end of the handler's lease an open intent waits before it is reconciled. The handler renews
    /// its lease while the directory call runs, so this only has to cover a missed renewal.
    /// </summary>
    public TimeSpan OrphanAge { get; set; } = TimeSpan.FromMinutes(2);

    /// <summary>Attempts after which an intent that keeps failing is reported (it is still retried).</summary>
    public int AlertAfterAttempts { get; set; } = 10;

    /// <summary>Longest wait before an intent is retried after the directory could not answer.</summary>
    public TimeSpan MaxRetryDelay { get; set; } = TimeSpan.FromMinutes(15);

    /// <summary>Closed intents (confirmed, failed, abandoned) are deleted after this time. Open ones never are.</summary>
    public TimeSpan Retention { get; set; } = TimeSpan.FromDays(7);

    public TimeSpan RetentionInterval { get; set; } = TimeSpan.FromHours(1);

    /// <summary>
    /// Clock difference tolerated between the directory and the database when deciding whether a Create produced the
    /// account: an account up to this much older than the intent still counts as created by it.
    /// </summary>
    public TimeSpan CreateClockSkew { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Accounts older than <see cref="CreateClockSkew"/> but within this window are published as ambiguous
    /// (<c>verified=false</c>) instead of abandoned: a larger skew than expected must not lose the event of a real Create.
    /// </summary>
    public TimeSpan CreateAmbiguousWindow { get; set; } = TimeSpan.FromMinutes(5);

    /// <summary>Seconds the directory may take to answer one check before it counts as unreachable.</summary>
    public int DirectoryTimeoutSeconds { get; set; } = 10;
}
