using System.Net;
using System.Text.Json;
using Bitai.LDAPGateway.Application.Common.Exceptions;
using Bitai.LDAPGateway.Application.Common.Interfaces;
using Bitai.LDAPGateway.Domain.Events;
using Microsoft.Extensions.DependencyInjection;

namespace Bitai.LDAPGateway.Api.FunctionalTests;

/// <summary>HTTP behaviour of the account-event feature: 503 when changes cannot be recorded, and /health/messaging.</summary>
public sealed class MessagingApiTests : IClassFixture<OAuthSecurityWebApplicationFactory>
{
   private const string InternalDetail = "Host=db;Password=LeakCheck-9f3a!";

   private readonly OAuthSecurityWebApplicationFactory _factory;

   public MessagingApiTests(OAuthSecurityWebApplicationFactory factory) => _factory = factory;

   private sealed class UnavailableJournal : IAccountOperationJournal
   {
      public Task<AccountOperationTicket> BeginAsync(AccountOperationStart start, CancellationToken cancellationToken) =>
         throw new MessagingUnavailableException("store down", TimeSpan.FromSeconds(30), new InvalidOperationException(InternalDetail));

      public Task CompleteAsync(AccountOperationTicket ticket, AccountDomainEvent domainEvent, CancellationToken cancellationToken) => Task.CompletedTask;
      public Task FailAsync(AccountOperationTicket ticket, CancellationToken cancellationToken) => Task.CompletedTask;
      public IDisposable StartHeartbeat(AccountOperationTicket ticket) => new NoHeartbeat();

      private sealed class NoHeartbeat : IDisposable { public void Dispose() { } }
   }

   private HttpClient ClientWithUnavailableStore() =>
      _factory.WithWebHostBuilder(b => b.ConfigureServices(s => s.AddScoped<IAccountOperationJournal, UnavailableJournal>())).CreateClient();

   [Theory]
   [InlineData("DELETE", "/api/EDU/LC/Directory/MsADUsers/jdoe")]
   [InlineData("PATCH", "/api/EDU/LC/Directory/MsADUsers/jdoe/disableBy")]
   public async Task WhenTheIntentCannotBeRecorded_TheApiAnswers503WithRetryAfter_AndLeaksNothing(string method, string url)
   {
      var client = ClientWithUnavailableStore();
      using var request = new HttpRequestMessage(new HttpMethod(method), url);
      if (method == "PATCH")
      {
         request.Content = new StringContent("{\"reason\":\"x\"}", System.Text.Encoding.UTF8, "application/json");
      }

      var response = await client.SendAsync(request);
      var body = await response.Content.ReadAsStringAsync();

      Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
      Assert.Equal("30", response.Headers.RetryAfter?.Delta?.TotalSeconds.ToString());
      Assert.DoesNotContain("LeakCheck", body);
      Assert.DoesNotContain("store down", body);
      Assert.DoesNotContain("StackTrace", body, StringComparison.OrdinalIgnoreCase);
      Assert.Contains("temporarily unavailable", body);
   }

   [Fact]
   public async Task WhenMessagingIsOff_TheMessagingHealthEndpointAnswersHealthy_WithoutTouchingAnyDependency()
   {
      var client = _factory.CreateClient();

      var response = await client.GetAsync("/health/messaging");
      var body = await response.Content.ReadAsStringAsync();

      Assert.Equal(HttpStatusCode.OK, response.StatusCode);
      using var json = JsonDocument.Parse(body);
      Assert.Equal("Healthy", json.RootElement.GetProperty("status").GetString());
      Assert.Contains("disabled", body, StringComparison.OrdinalIgnoreCase);
   }

   [Fact]
   public async Task TheMessagingHealthEndpoint_IsNotAnonymous()
   {
      var client = _factory.WithStandardSecurity().CreateClient();

      var response = await client.GetAsync("/health/messaging");

      Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
   }

   [Fact]
   public async Task TheReadinessProbe_DoesNotDependOnMessaging()
   {
      var client = ClientWithUnavailableStore();

      var response = await client.GetAsync("/health/ready");

      Assert.Equal(HttpStatusCode.OK, response.StatusCode);
   }
}
