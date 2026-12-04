using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;

namespace Bitai.LDAPGateway.Infrastructure.Messaging;

/// <summary>Whether the account-event messaging feature is on for this process.</summary>
/// <remarks>
/// <c>RabbitMq:Enabled</c> is honoured only in Development, Testing and Staging. In Production the feature is always
/// on, so a missing or invalid configuration fails the startup instead of silently disabling the events.
/// </remarks>
public sealed record MessagingFeature(bool Enabled)
{
    public static MessagingFeature From(IConfiguration configuration, IHostEnvironment environment) =>
        new(environment.IsProduction() || configuration.GetValue<bool>($"{Options.RabbitMqOptions.SectionName}:Enabled"));
}
