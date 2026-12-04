using Bitai.LDAPGateway.Application.Common.Caching;
using Bitai.LDAPGateway.Application.Common.Interfaces;
using Bitai.LDAPGateway.Application.Common.Models;
using Bitai.LDAPGateway.Domain.Events;

namespace Bitai.LDAPGateway.Application.Common;

/// <summary>
/// Base class of the handlers that mutate an account and must notify other services when the mutation succeeds
/// (create, disable, change password, delete).
/// </summary>
public abstract class AccountMutationHandlerBase : DirectoryLdapHandlerBase
{
    private readonly IAccountOperationJournal _journal;

    protected AccountMutationHandlerBase(
        IDomainEventPublisher domainEventPublisher,
        DirectoryCache cache,
        IAccountOperationJournal journal)
        : base(domainEventPublisher, cache)
    {
        _journal = journal;
    }

    /// <summary>
    /// Records the intent, runs the directory mutation and, on success, invalidates the cache and confirms the
    /// intent together with its event.
    /// </summary>
    /// <param name="invalidateCache">False only when the mutation cannot alter any cached read (password change).</param>
    /// <param name="buildEvent">Builds the event from the ticket, the instant the directory call returned and its result.</param>
    /// <exception cref="Exceptions.MessagingUnavailableException">
    /// The intent could not be recorded; the directory was <b>not</b> called.
    /// </exception>
    protected async Task<TResult> ExecuteAccountMutationAsync<TResult>(
        string operationName,
        LdapRequestContext context,
        AccountOperationStart start,
        Func<Task<TResult>> operation,
        Func<AccountOperationTicket, DateTime, TResult, AccountDomainEvent> buildEvent,
        bool invalidateCache,
        CancellationToken cancellationToken)
        where TResult : Result
    {
        var ticket = await _journal.BeginAsync(start, cancellationToken);

        // An exception leaves the intent Pending on purpose: the outcome in the directory is unknown, so the
        // reconciler (not this request) decides whether the operation happened.
        TResult result;
        using (_journal.StartHeartbeat(ticket))
        {
            result = await operation();
        }

        var ldapCompletedUtc = DateTime.UtcNow;

        // The directory call already returned: recording its outcome must not depend on the request being alive.
        if (result.IsSuccess)
        {
            if (invalidateCache)
            {
                // Invalidate before the event is enqueued so a consumer reacting to it does not read a stale entry.
                await InvalidateProfileCacheAsync(operationName, context);
            }

            await _journal.CompleteAsync(ticket, buildEvent(ticket, ldapCompletedUtc, result), CancellationToken.None);
        }
        else
        {
            await _journal.FailAsync(ticket, CancellationToken.None);
        }

        await PublishCompletedAsync(operationName, context, result.IsSuccess, result, cancellationToken);

        return result;
    }
}
