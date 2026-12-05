using Bitai.LDAPGateway.Domain.Enums;
using Bitai.LDAPGateway.Domain.Events;

namespace Bitai.LDAPGateway.Application.Common.Interfaces;

/// <summary>
/// Durable record of an account mutation and of the event that reports it.
/// </summary>
/// <remarks>
/// The directory and the message store cannot share a transaction, so a mutation is recorded as an <i>intent</i>
/// before the directory call and confirmed afterwards; confirming the intent and enqueuing the event in the
/// outbox is one atomic step. Implementations never accept or store the account password.
/// </remarks>
public interface IAccountOperationJournal
{
    /// <summary>
    /// Records the intent. It runs <b>before</b> the directory call; when it throws
    /// <see cref="Exceptions.MessagingUnavailableException"/> the directory must not be called.
    /// </summary>
    Task<AccountOperationTicket> BeginAsync(AccountOperationStart start, CancellationToken cancellationToken);

    /// <summary>Marks the intent confirmed and enqueues the event for <paramref name="domainEvent"/> atomically.</summary>
    /// <remarks>
    /// Must not throw for infrastructure failures: the directory change already happened, so a failure here is
    /// logged and counted, and the intent stays pending for the reconciler.
    /// </remarks>
    Task CompleteAsync(AccountOperationTicket ticket, AccountDomainEvent domainEvent, CancellationToken cancellationToken);

    /// <summary>Marks the intent failed (the directory reported an error); no event is published.</summary>
    Task FailAsync(AccountOperationTicket ticket, CancellationToken cancellationToken);

    /// <summary>
    /// Keeps the lease of the intent alive while the directory call runs, so the reconciler does not take over a slow
    /// but healthy operation. Dispose it when the call returns. Best effort: it never throws, never blocks and never
    /// cancels the directory call.
    /// </summary>
    IDisposable StartHeartbeat(AccountOperationTicket ticket);
}

/// <summary>What the handler knows before calling the directory. Never contains a password.</summary>
public sealed record AccountOperationStart(
    string Operation,
    string ServerProfile,
    CatalogType CatalogType,
    LdapIdentifierAttribute IdentifierAttribute,
    string Identifier,
    AccountEventDetails Details);

/// <summary>Operation-specific data kept with the intent so that the event can be rebuilt later.</summary>
public sealed record AccountEventDetails(
    string? SamAccountName = null,
    string? DistinguishedName = null,
    string? Reason = null,
    bool? MustChangeAtNextLogon = null);

/// <summary>Handle returned by <see cref="IAccountOperationJournal.BeginAsync"/>.</summary>
/// <param name="CreatedTimestamp"><see cref="System.Diagnostics.Stopwatch.GetTimestamp"/> before the intent was recorded (metrics only).</param>
/// <param name="DirectoryStartedTimestamp"><see cref="System.Diagnostics.Stopwatch.GetTimestamp"/> once the intent was recorded (metrics only).</param>
public sealed record AccountOperationTicket(
    Guid EventId,
    Guid LeaseToken,
    long CreatedTimestamp = 0,
    long DirectoryStartedTimestamp = 0);
