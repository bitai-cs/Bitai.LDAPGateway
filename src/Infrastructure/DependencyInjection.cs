using Bitai.LDAPGateway.Application.Common.Interfaces;
using Bitai.LDAPGateway.Infrastructure.Caching;
using Bitai.LDAPGateway.Infrastructure.Messaging;
using Bitai.LDAPGateway.Infrastructure.Options;
using Bitai.LDAPGateway.Infrastructure.Services;
using Bitai.LDAPHelper.LdapAdapters;
using Bitai.LDAPHelper.LdapAdapters.LdapHelperMock;
using Bitai.LDAPHelper.LdapAdapters.Novell;
using JasperFx.CodeGeneration.Frames;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace Bitai.LDAPGateway.Infrastructure;

public static class DependencyInjection
{
    /// <param name="environment">
    /// Needed to decide whether account-event messaging is on (always on in Production). When omitted the process is
    /// treated as non-production and <c>RabbitMq:Enabled</c> decides.
    /// </param>
    public static IServiceCollection AddInfrastructure(this IServiceCollection services, IConfiguration configuration, IHostEnvironment? environment = null)
    {
        services
            .AddOptions<LdapServerProfilesOptions>()
            .BindConfiguration(LdapServerProfilesOptions.SectionName)
            .Validate(options => options.Count > 0, "At least one LDAP server profile must be configured.")
            .ValidateOnStart();

        services.TryAddEnumerable(ServiceDescriptor.Singleton<IValidateOptions<LdapServerProfilesOptions>, LdapServerProfilesValidator>());

        services.AddCaching(configuration);

        services
            .AddOptions<ServiceConnectionAdapterOptions>()
            .BindConfiguration(ServiceConnectionAdapterOptions.SectionName)
            .Validate(options => options.AdapterType == LdapAdapterType.NovellLdapAdapter
                || options.AdapterType == LdapAdapterType.MockAdapter,
                "AdapterType must be either 'NovellLdapAdapter' or 'MockAdapter'.")
            .ValidateOnStart();

        var adapterOptions = configuration
            .GetSection(ServiceConnectionAdapterOptions.SectionName)
            .Get<ServiceConnectionAdapterOptions>() ?? new();

        switch (adapterOptions.AdapterType)
        {
            case LdapAdapterType.NovellLdapAdapter:
                services.AddScoped<ILdapConnectionFactoryAdapter, NovellLdapConnectionFactoryAdapter>();
                break;
            case LdapAdapterType.MockAdapter:
                services.AddScoped<ILdapConnectionFactoryAdapter, MockLdapPersistentConnectionFactoryAdapter>();
                break;
            default:
                throw new InvalidOperationException($"Unsupported adapter type: {adapterOptions.AdapterType}");
        }

        services.AddScoped<IDirectoryServiceProvider, BitaiLdapHelperProvider>();

        services.AddScoped<IDirectoryServiceConnector, DirectoryServiceConnector>();
        
        services.AddScoped<IServerProfileReadService, LdapServerProfileReadService>();

        services.AddScoped<IDomainEventPublisher, WolverineDomainEventPublisher>();

        services.AddAccountEventMessaging(configuration, environment ?? new DefaultHostEnvironment());

        return services;
    }
}

/// <summary>Stand-in used when the caller does not provide an environment (tests): a non-production host.</summary>
internal sealed class DefaultHostEnvironment : IHostEnvironment
{
    public string EnvironmentName { get; set; } = Environments.Development;
    public string ApplicationName { get; set; } = "Bitai.LDAPGateway";
    public string ContentRootPath { get; set; } = AppContext.BaseDirectory;
    public Microsoft.Extensions.FileProviders.IFileProvider ContentRootFileProvider { get; set; } = new Microsoft.Extensions.FileProviders.NullFileProvider();
}
