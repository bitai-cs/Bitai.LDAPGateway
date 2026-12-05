using Bitai.LDAPGateway.Application.Common.Exceptions;
using Bitai.LDAPGateway.Application.Common.Interfaces;
using Bitai.LDAPGateway.Application.Common.Models;
using Bitai.LDAPGateway.Application.Directory.Commands.CreateMsAdUser;
using Bitai.LDAPGateway.Application.Directory.Commands.DeleteMsAdUser;
using Bitai.LDAPGateway.Application.Directory.Commands.DisableMsAdUser;
using Bitai.LDAPGateway.Application.Directory.Commands.SetMsAdUserPassword;
using Bitai.LDAPGateway.Domain.Enums;
using Bitai.LDAPGateway.Domain.Events;
using Moq;
using static Bitai.LDAPGateway.Application.UnitTests.DirectoryTestSupport;

namespace Bitai.LDAPGateway.Application.UnitTests;

/// <summary>The account handlers record an intent before the directory call and confirm it, with its event, only on success.</summary>
public sealed class AccountEventJournalTests
{
   private const string Secret = "LeakCheck-9f3a!";

   private static CreateMsAdUserCommand NewCreateCommand() =>
      new(Profile, Catalog)
      {
         DistinguishedNameOfContainer = "OU=Users,DC=ie,DC=edu,DC=pe",
         DistinguishedName = "CN=John,OU=Users,DC=ie,DC=edu,DC=pe",
         Cn = "John",
         DisplayName = "John Doe",
         SAMAccountName = "jdoe",
         ObjectClass = ["user"],
         Password = Secret
      };

   private static void VerifyNoEvent(DirectoryTestSupport s) =>
      s.Journal.Verify(j => j.CompleteAsync(It.IsAny<AccountOperationTicket>(), It.IsAny<AccountDomainEvent>(), It.IsAny<CancellationToken>()), Times.Never);

   // Create

   [Fact]
   public async Task Create_Success_RecordsIntentThenConfirmsWithAccountCreatedEvent()
   {
      var s = new DirectoryTestSupport();
      s.Connector
         .Setup(c => c.CreateMsAdUserAsync(It.IsAny<LdapRequestContext>(), It.IsAny<CreateMsAdUserDto>(), It.IsAny<CancellationToken>()))
         .ReturnsAsync(Result<LdapEntryDto>.Success(Entry()));
      AccountDomainEvent? published = null;
      s.Journal
         .Setup(j => j.CompleteAsync(It.IsAny<AccountOperationTicket>(), It.IsAny<AccountDomainEvent>(), It.IsAny<CancellationToken>()))
         .Callback<AccountOperationTicket, AccountDomainEvent, CancellationToken>((_, e, _) => published = e)
         .Returns(Task.CompletedTask);

      var before = DateTime.UtcNow;
      await new CreateMsAdUserCommandHandler(s.Connector.Object, s.Publisher.Object, s.Cache, s.Journal.Object)
         .Handle(NewCreateCommand(), CancellationToken.None);
      var after = DateTime.UtcNow;

      s.Journal.Verify(j => j.BeginAsync(
         It.Is<AccountOperationStart>(x => x.Operation == "CreateMsAdUser"
            && x.ServerProfile == Profile && x.CatalogType == Catalog
            && x.IdentifierAttribute == LdapIdentifierAttribute.SAMAccountName && x.Identifier == "jdoe"
            && x.Details.SamAccountName == "jdoe"),
         It.IsAny<CancellationToken>()), Times.Once);

      var created = Assert.IsType<AccountCreatedDomainEvent>(published);
      Assert.Equal(TicketEventId, created.EventId);
      Assert.Equal("jdoe", created.SamAccountName);
      Assert.Equal("CN=John,OU=Users,DC=ie,DC=edu,DC=pe", created.DistinguishedName);
      Assert.InRange(created.OccurredOnUtc, before, after);
      s.Journal.Verify(j => j.FailAsync(It.IsAny<AccountOperationTicket>(), It.IsAny<CancellationToken>()), Times.Never);
   }

   [Fact]
   public async Task Create_DirectoryFailure_MarksIntentFailedAndPublishesNoEvent()
   {
      var s = new DirectoryTestSupport();
      s.Connector
         .Setup(c => c.CreateMsAdUserAsync(It.IsAny<LdapRequestContext>(), It.IsAny<CreateMsAdUserDto>(), It.IsAny<CancellationToken>()))
         .ReturnsAsync(Result<LdapEntryDto>.Failure(Failure));

      await new CreateMsAdUserCommandHandler(s.Connector.Object, s.Publisher.Object, s.Cache, s.Journal.Object)
         .Handle(NewCreateCommand(), CancellationToken.None);

      s.Journal.Verify(j => j.FailAsync(It.Is<AccountOperationTicket>(t => t.EventId == TicketEventId), It.IsAny<CancellationToken>()), Times.Once);
      VerifyNoEvent(s);
   }

   // Disable

   [Fact]
   public async Task Disable_Success_ConfirmsWithAccountDisabledEventCarryingTheReason()
   {
      var s = new DirectoryTestSupport();
      s.Connector
         .Setup(c => c.DisableMsAdUserAsync(It.IsAny<LdapRequestContext>(), It.IsAny<LdapIdentifierAttribute>(), It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
         .ReturnsAsync(Result.Success());

      await new DisableMsAdUserCommandHandler(s.Connector.Object, s.Publisher.Object, s.Cache, s.Journal.Object)
         .Handle(new DisableMsAdUserCommand(Profile, Catalog, LdapIdentifierAttribute.SAMAccountName, "jdoe", "left company"), CancellationToken.None);

      s.Journal.Verify(j => j.CompleteAsync(
         It.Is<AccountOperationTicket>(t => t.EventId == TicketEventId),
         It.Is<AccountDomainEvent>(e => e is AccountDisabledDomainEvent
            && ((AccountDisabledDomainEvent)e).Reason == "left company"
            && e.Identifier == "jdoe" && e.ServerProfile == Profile && e.CatalogType == Catalog),
         It.IsAny<CancellationToken>()), Times.Once);
   }

   // Password

   [Fact]
   public async Task Password_Success_ConfirmsWithAccountPasswordChangedEvent_AndNothingCarriesThePassword()
   {
      var s = new DirectoryTestSupport();
      s.Connector
         .Setup(c => c.SetMsAdUserPasswordAsync(It.IsAny<LdapRequestContext>(), It.IsAny<LdapIdentifierAttribute>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
         .ReturnsAsync(Result.Success());

      await new SetMsAdUserPasswordCommandHandler(s.Connector.Object, s.Publisher.Object, s.Cache, s.Journal.Object)
         .Handle(new SetMsAdUserPasswordCommand(Profile, Catalog, LdapIdentifierAttribute.SAMAccountName, "jdoe", Secret, true), CancellationToken.None);

      s.Journal.Verify(j => j.BeginAsync(
         It.Is<AccountOperationStart>(x => x.Operation == "SetMsAdUserPassword"
            && x.Details.MustChangeAtNextLogon == true
            && !x.ToString()!.Contains(Secret) && !x.Details.ToString()!.Contains(Secret)),
         It.IsAny<CancellationToken>()), Times.Once);
      s.Journal.Verify(j => j.CompleteAsync(
         It.IsAny<AccountOperationTicket>(),
         It.Is<AccountDomainEvent>(e => e is AccountPasswordChangedDomainEvent
            && ((AccountPasswordChangedDomainEvent)e).MustChangeAtNextLogon && !e.ToString()!.Contains(Secret)),
         It.IsAny<CancellationToken>()), Times.Once);
      s.VerifyProfileNotInvalidated();
   }

   // Delete

   [Theory]
   [InlineData(LdapIdentifierAttribute.DistinguishedName, "CN=John,DC=ie", "CN=John,DC=ie")]
   [InlineData(LdapIdentifierAttribute.SAMAccountName, "jdoe", null)]
   public async Task Delete_Success_ConfirmsWithAccountDeletedEvent_AndLastKnownDnOnlyWhenKnown(LdapIdentifierAttribute attribute, string identifier, string? expectedDn)
   {
      var s = new DirectoryTestSupport();
      s.Connector
         .Setup(c => c.DeleteMsAdUserAsync(It.IsAny<LdapRequestContext>(), It.IsAny<LdapIdentifierAttribute>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
         .ReturnsAsync(Result.Success());

      await new DeleteMsAdUserCommandHandler(s.Connector.Object, s.Publisher.Object, s.Cache, s.Journal.Object)
         .Handle(new DeleteMsAdUserCommand(Profile, Catalog, attribute, identifier), CancellationToken.None);

      s.Journal.Verify(j => j.CompleteAsync(
         It.IsAny<AccountOperationTicket>(),
         It.Is<AccountDomainEvent>(e => e is AccountDeletedDomainEvent && ((AccountDeletedDomainEvent)e).DistinguishedName == expectedDn && e.Identifier == identifier),
         It.IsAny<CancellationToken>()), Times.Once);
   }

   // Outage and ordering

   [Fact]
   public async Task WhenTheIntentCannotBeRecorded_TheDirectoryIsNotCalled_AndTheCacheIsNotInvalidated()
   {
      var s = new DirectoryTestSupport();
      s.Journal
         .Setup(j => j.BeginAsync(It.IsAny<AccountOperationStart>(), It.IsAny<CancellationToken>()))
         .ThrowsAsync(new MessagingUnavailableException("store down"));

      await Assert.ThrowsAsync<MessagingUnavailableException>(() =>
         new DeleteMsAdUserCommandHandler(s.Connector.Object, s.Publisher.Object, s.Cache, s.Journal.Object)
            .Handle(new DeleteMsAdUserCommand(Profile, Catalog, LdapIdentifierAttribute.SAMAccountName, "jdoe"), CancellationToken.None));

      s.Connector.Verify(c => c.DeleteMsAdUserAsync(It.IsAny<LdapRequestContext>(), It.IsAny<LdapIdentifierAttribute>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
      s.VerifyProfileNotInvalidated();
      VerifyNoEvent(s);
   }

   [Fact]
   public async Task WhenTheDirectoryThrows_TheIntentStaysPending_NeitherConfirmedNorFailed()
   {
      var s = new DirectoryTestSupport();
      s.Connector
         .Setup(c => c.DisableMsAdUserAsync(It.IsAny<LdapRequestContext>(), It.IsAny<LdapIdentifierAttribute>(), It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
         .ThrowsAsync(new TimeoutException("ldap timeout"));

      await Assert.ThrowsAsync<TimeoutException>(() =>
         new DisableMsAdUserCommandHandler(s.Connector.Object, s.Publisher.Object, s.Cache, s.Journal.Object)
            .Handle(new DisableMsAdUserCommand(Profile, Catalog, LdapIdentifierAttribute.SAMAccountName, "jdoe", null), CancellationToken.None));

      // The outcome in the directory is unknown: the reconciler decides, not this request.
      VerifyNoEvent(s);
      s.Journal.Verify(j => j.FailAsync(It.IsAny<AccountOperationTicket>(), It.IsAny<CancellationToken>()), Times.Never);
   }

   [Fact]
   public async Task TheCacheIsInvalidatedBeforeTheEventIsConfirmed()
   {
      var s = new DirectoryTestSupport();
      var order = new List<string>();
      s.Connector
         .Setup(c => c.DeleteMsAdUserAsync(It.IsAny<LdapRequestContext>(), It.IsAny<LdapIdentifierAttribute>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
         .ReturnsAsync(Result.Success());
      s.Invalidator
         .Setup(i => i.InvalidateAsync(It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>()))
         .Callback(() => order.Add("invalidate"))
         .Returns(Task.CompletedTask);
      s.Journal
         .Setup(j => j.CompleteAsync(It.IsAny<AccountOperationTicket>(), It.IsAny<AccountDomainEvent>(), It.IsAny<CancellationToken>()))
         .Callback(() => order.Add("confirm"))
         .Returns(Task.CompletedTask);

      await new DeleteMsAdUserCommandHandler(s.Connector.Object, s.Publisher.Object, s.Cache, s.Journal.Object)
         .Handle(new DeleteMsAdUserCommand(Profile, Catalog, LdapIdentifierAttribute.SAMAccountName, "jdoe"), CancellationToken.None);

      Assert.Equal(["invalidate", "confirm"], order);
   }

   [Fact]
   public async Task TheConfirmationDoesNotDependOnTheRequestToken()
   {
      var s = new DirectoryTestSupport();
      using var cts = new CancellationTokenSource();
      s.Connector
         .Setup(c => c.DeleteMsAdUserAsync(It.IsAny<LdapRequestContext>(), It.IsAny<LdapIdentifierAttribute>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
         .Returns(() => { cts.Cancel(); return Task.FromResult(Result.Success()); });

      await new DeleteMsAdUserCommandHandler(s.Connector.Object, s.Publisher.Object, s.Cache, s.Journal.Object)
         .Handle(new DeleteMsAdUserCommand(Profile, Catalog, LdapIdentifierAttribute.SAMAccountName, "jdoe"), cts.Token);

      // The directory call already returned: recording its outcome must still happen although the client went away.
      s.Journal.Verify(j => j.CompleteAsync(It.IsAny<AccountOperationTicket>(), It.IsAny<AccountDomainEvent>(), CancellationToken.None), Times.Once);
   }
   [Fact]
   public async Task TheLeaseHeartbeatRunsOnlyWhileTheDirectoryCallRuns()
   {
      var s = new DirectoryTestSupport();
      var order = new List<string>();
      var heartbeat = new Mock<IDisposable>();
      heartbeat.Setup(h => h.Dispose()).Callback(() => order.Add("heartbeat-stopped"));
      s.Journal.Setup(j => j.StartHeartbeat(It.Is<AccountOperationTicket>(t => t.EventId == TicketEventId)))
         .Callback(() => order.Add("heartbeat-started")).Returns(heartbeat.Object);
      s.Connector
         .Setup(c => c.DeleteMsAdUserAsync(It.IsAny<LdapRequestContext>(), It.IsAny<LdapIdentifierAttribute>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
         .Returns(() => { order.Add("directory"); return Task.FromResult(Result.Success()); });
      s.Journal
         .Setup(j => j.CompleteAsync(It.IsAny<AccountOperationTicket>(), It.IsAny<AccountDomainEvent>(), It.IsAny<CancellationToken>()))
         .Callback(() => order.Add("confirm")).Returns(Task.CompletedTask);

      await new DeleteMsAdUserCommandHandler(s.Connector.Object, s.Publisher.Object, s.Cache, s.Journal.Object)
         .Handle(new DeleteMsAdUserCommand(Profile, Catalog, LdapIdentifierAttribute.SAMAccountName, "jdoe"), CancellationToken.None);

      Assert.Equal(["heartbeat-started", "directory", "heartbeat-stopped", "confirm"], order);
   }

   [Fact]
   public async Task TheLeaseHeartbeatIsStoppedEvenWhenTheDirectoryThrows()
   {
      var s = new DirectoryTestSupport();
      var heartbeat = new Mock<IDisposable>();
      s.Journal.Setup(j => j.StartHeartbeat(It.IsAny<AccountOperationTicket>())).Returns(heartbeat.Object);
      s.Connector
         .Setup(c => c.DisableMsAdUserAsync(It.IsAny<LdapRequestContext>(), It.IsAny<LdapIdentifierAttribute>(), It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
         .ThrowsAsync(new TimeoutException("ldap timeout"));

      await Assert.ThrowsAsync<TimeoutException>(() =>
         new DisableMsAdUserCommandHandler(s.Connector.Object, s.Publisher.Object, s.Cache, s.Journal.Object)
            .Handle(new DisableMsAdUserCommand(Profile, Catalog, LdapIdentifierAttribute.SAMAccountName, "jdoe", null), CancellationToken.None));

      heartbeat.Verify(h => h.Dispose(), Times.Once);
   }
}
