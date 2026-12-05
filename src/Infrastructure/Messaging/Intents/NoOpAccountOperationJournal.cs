using Bitai.LDAPGateway.Application.Common.Interfaces;
using Bitai.LDAPGateway.Domain.Events;

namespace Bitai.LDAPGateway.Infrastructure.Messaging.Intents;

/// <summary>Used when messaging is switched off (Development, Testing, Staging only): nothing is recorded or published.</summary>
public sealed class NoOpAccountOperationJournal : IAccountOperationJournal
{
    public Task<AccountOperationTicket> BeginAsync(AccountOperationStart start, CancellationToken cancellationToken) =>
        Task.FromResult(new AccountOperationTicket(Guid.NewGuid(), Guid.NewGuid()));

    public Task CompleteAsync(AccountOperationTicket ticket, AccountDomainEvent domainEvent, CancellationToken cancellationToken) =>
        Task.CompletedTask;

    public Task FailAsync(AccountOperationTicket ticket, CancellationToken cancellationToken) =>
        Task.CompletedTask;

    public IDisposable StartHeartbeat(AccountOperationTicket ticket) => NullDisposable.Instance;

    private sealed class NullDisposable : IDisposable
    {
        public static readonly NullDisposable Instance = new();
        public void Dispose() { }
    }
}
