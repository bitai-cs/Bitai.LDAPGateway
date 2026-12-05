using Bitai.LDAPGateway.Infrastructure.Messaging.Options;

namespace Bitai.LDAPGateway.Infrastructure.Messaging.Health;

/// <summary>Cached measurement of the Outbox and of the open intents. Contains no account identifiers.</summary>
/// <param name="OldestAge">Age of the oldest message still in the Outbox; null when empty or when it cannot be derived.</param>
/// <param name="MeasurementError">Set (and the numbers are the last good ones) when the last refresh failed.</param>
public sealed record OutboxBacklogSnapshot(
    long Rows,
    long SizeBytes,
    TimeSpan? OldestAge,
    long MaxAttempts,
    long OpenIntents,
    long OrphanedIntents,
    bool CircuitBreakerOpen,
    DateTime? MeasuredUtc,
    string? MeasurementError,
    long StuckIntents = 0)
{
    public static OutboxBacklogSnapshot Empty { get; } = new(0, 0, null, 0, 0, 0, false, null, null);
}

/// <summary>Read side of the backlog monitor, used by the health check and the metrics.</summary>
public interface IOutboxBacklog
{
    OutboxBacklogSnapshot Snapshot { get; }
}

/// <summary>Gate evaluated before the intent insert. Throws <see cref="Application.Common.Exceptions.MessagingUnavailableException"/> while open.</summary>
public interface IOutboxCircuitBreaker
{
    void ThrowIfOpen();
}

/// <summary>Pure decision logic of the circuit breaker (open at the limit, close below a fraction of it).</summary>
public static class CircuitBreakerPolicy
{
    private const long BytesPerMegabyte = 1024 * 1024;

    public static bool Evaluate(bool currentlyOpen, long rows, long sizeBytes, TimeSpan? oldestAge, OutboxLimitsOptions limits)
    {
        if (!limits.Enabled)
        {
            return false;
        }

        var maxBytes = limits.MaxSizeMegabytes * BytesPerMegabyte;
        var age = oldestAge ?? TimeSpan.Zero;

        if (!currentlyOpen)
        {
            return rows >= limits.MaxRows || sizeBytes >= maxBytes || age >= limits.MaxOldestAge;
        }

        // Hysteresis: it stays open until every measure is below the recovery fraction of its limit.
        var ratio = limits.RecoveryRatio;
        var recovered = rows < limits.MaxRows * ratio
            && sizeBytes < maxBytes * ratio
            && age < TimeSpan.FromTicks((long)(limits.MaxOldestAge.Ticks * ratio));

        return !recovered;
    }
}
