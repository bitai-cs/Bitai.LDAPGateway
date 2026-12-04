using Bitai.LDAPGateway.Application.Common.Interfaces;
using Bitai.LDAPGateway.Infrastructure.Messaging.Health;
using Bitai.LDAPGateway.Infrastructure.Messaging.Intents;
using Bitai.LDAPGateway.Infrastructure.Messaging.Options;
using Bitai.LDAPGateway.Infrastructure.Messaging.Reconciliation;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Npgsql;

namespace Bitai.LDAPGateway.Infrastructure.Messaging;

public static class MessagingServiceCollectionExtensions
{
    /// <summary>
    /// Registers the account-event feature: intent store, circuit breaker, health check and metrics when messaging is
    /// enabled, or a no-op journal when it is not. Always registers the <c>messaging</c> health check so that
    /// <c>/health/messaging</c> answers in every environment.
    /// </summary>
    public static IServiceCollection AddAccountEventMessaging(
        this IServiceCollection services,
        IConfiguration configuration,
        IHostEnvironment environment)
    {
        var feature = MessagingFeature.From(configuration, environment);
        services.AddSingleton(feature);

        if (!feature.Enabled)
        {
            services.AddScoped<IAccountOperationJournal, NoOpAccountOperationJournal>();
            services.AddHealthChecks().AddCheck<MessagingDisabledHealthCheck>("messaging", tags: [MessagingHealthCheck.Tag]);
            return services;
        }

        services.TryAddEnumerable(ServiceDescriptor.Singleton<IValidateOptions<RabbitMqOptions>, RabbitMqOptionsValidator>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IValidateOptions<MessageStoreOptions>, MessageStoreOptionsValidator>());

        services.AddOptions<RabbitMqOptions>().Bind(configuration.GetSection(RabbitMqOptions.SectionName)).ValidateOnStart();
        services.AddOptions<MessageStoreOptions>().Bind(configuration.GetSection(MessageStoreOptions.SectionName)).ValidateOnStart();

        services.AddSingleton(serviceProvider =>
        {
            var store = serviceProvider.GetRequiredService<IOptions<MessageStoreOptions>>().Value;
            var builder = new NpgsqlConnectionStringBuilder(store.ConnectionString);

            // Fail fast instead of hanging a request when PostgreSQL is down (the caller turns it into a 503).
            if (!builder.ContainsKey("Timeout")) builder.Timeout = 5;
            if (string.IsNullOrEmpty(builder.ApplicationName)) builder.ApplicationName = "Bitai.LDAPGateway";

            return NpgsqlDataSource.Create(builder);
        });

        services.AddSingleton<OutboxBacklogMonitor>();
        services.AddSingleton<IOutboxBacklog>(sp => sp.GetRequiredService<OutboxBacklogMonitor>());
        services.AddSingleton<IOutboxCircuitBreaker>(sp => sp.GetRequiredService<OutboxBacklogMonitor>());
        services.AddHostedService<MessageStoreSchemaInitializer>();
        services.AddHostedService(sp => sp.GetRequiredService<OutboxBacklogMonitor>());

        services.AddSingleton<IntentConfirmer>();
        services.AddScoped<IAccountStateProbe, DirectoryAccountStateProbe>();
        services.AddScoped<IAccountOperationJournal, PostgresAccountOperationJournal>();

        // Recovery of unconfirmed operations and retention. Every instance runs it; the lease keeps them apart.
        services.AddSingleton<IntentReconciler>();
        if (configuration.GetValue<bool?>($"{MessageStoreOptions.SectionName}:Reconciler:Enabled") ?? true)
        {
            services.AddHostedService(sp => sp.GetRequiredService<IntentReconciler>());
        }

        services.AddSingleton<MessagingGauges>();
        services.AddHostedService(sp => sp.GetRequiredService<MessagingGauges>());

        services.AddHealthChecks().AddCheck<MessagingHealthCheck>("messaging", tags: [MessagingHealthCheck.Tag]);

        return services;
    }
}
