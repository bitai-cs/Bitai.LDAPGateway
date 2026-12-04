namespace Bitai.LDAPGateway.Application.Common.Exceptions;

/// <summary>
/// The message store cannot record the operation (PostgreSQL unavailable, or the outbox backlog circuit breaker is open).
/// Raised <b>before</b> the directory is called, so the client can safely retry; the API maps it to 503.
/// </summary>
public sealed class MessagingUnavailableException : Exception
{
    public MessagingUnavailableException(string message, TimeSpan? retryAfter = null, Exception? innerException = null)
        : base(message, innerException)
    {
        RetryAfter = retryAfter;
    }

    /// <summary>Suggested wait before retrying, when known.</summary>
    public TimeSpan? RetryAfter { get; }
}
