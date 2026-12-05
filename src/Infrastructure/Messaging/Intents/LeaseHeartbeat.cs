using Microsoft.Extensions.Logging;

namespace Bitai.LDAPGateway.Infrastructure.Messaging.Intents;

/// <summary>
/// Renews the lease of an intent while a directory call runs. Best effort by design: whatever happens to a renewal
/// (PostgreSQL slow, down, a tick racing with shutdown) is logged and counted, and never reaches the directory call.
/// </summary>
public sealed class LeaseHeartbeat : IDisposable
{
    private readonly TimeSpan _interval;
    private readonly Func<CancellationToken, Task> _renew;
    private readonly ILogger _logger;
    private readonly Guid _eventId;
    private readonly CancellationTokenSource _stop = new();

    public LeaseHeartbeat(TimeSpan interval, Func<CancellationToken, Task> renew, ILogger logger, Guid eventId)
    {
        _interval = interval;
        _renew = renew;
        _logger = logger;
        _eventId = eventId;
    }

    public void Start() => _ = Task.Run(RunAsync);

    private async Task RunAsync()
    {
        try
        {
            using var timer = new PeriodicTimer(_interval);

            while (await timer.WaitForNextTickAsync(_stop.Token))
            {
                try
                {
                    await _renew(_stop.Token);
                }
                catch (OperationCanceledException) when (_stop.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception ex)
                {
                    MessagingMetrics.HeartbeatFailures.Add(1);
                    _logger.LogWarning(ex, "Could not renew the lease of intent {EventId}; the directory call continues.", _eventId);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Stopped: the directory call returned.
        }
        catch (ObjectDisposedException)
        {
            // A tick racing with shutdown (found in spike S3).
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "The lease heartbeat of intent {EventId} stopped unexpectedly.", _eventId);
        }
    }

    public void Dispose()
    {
        try { _stop.Cancel(); }
        catch (ObjectDisposedException) { }
    }
}
