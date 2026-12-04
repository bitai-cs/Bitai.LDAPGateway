using Bitai.LDAPGateway.Infrastructure.Messaging.Events;
using Bitai.LDAPGateway.Infrastructure.Messaging.Options;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Wolverine;
using Wolverine.Postgresql;
using Wolverine.RabbitMQ;
using Wolverine.RabbitMQ.Internal;

namespace Bitai.LDAPGateway.Infrastructure.Messaging;

/// <summary>Wolverine side of the account-event feature: PostgreSQL message store, RabbitMQ transport and publishing rules.</summary>
public static class MessagingWolverineExtensions
{
    /// <summary>
    /// Wires the durable outbox (PostgreSQL) and the RabbitMQ topic exchange. Does nothing when messaging is disabled.
    /// Call it from the Wolverine configuration of the host (composition root).
    /// </summary>
    /// <exception cref="OptionsValidationException">The configuration is invalid; the process must not start.</exception>
    public static void ConfigureAccountEventMessaging(this WolverineOptions options, IConfiguration configuration, IHostEnvironment environment)
    {
        if (!MessagingFeature.From(configuration, environment).Enabled)
        {
            return;
        }

        var rabbit = configuration.GetSection(RabbitMqOptions.SectionName).Get<RabbitMqOptions>() ?? new RabbitMqOptions();
        var store = configuration.GetSection(MessageStoreOptions.SectionName).Get<MessageStoreOptions>() ?? new MessageStoreOptions();

        // Wolverine is configured before the options pipeline runs: fail fast here with the same rules.
        ThrowIfInvalid(typeof(RabbitMqOptions), new RabbitMqOptionsValidator(environment).Validate(null, rabbit));
        ThrowIfInvalid(typeof(MessageStoreOptions), new MessageStoreOptionsValidator().Validate(null, store));

        // Defaults drain a backlog at about 19 events/s after a restart; these reach about 1,200 events/s (spike S4).
        options.Durability.RecoveryBatchSize = store.Durability.RecoveryBatchSize;
        options.Durability.StoreOutgoingBatchSize = store.Durability.StoreOutgoingBatchSize;
        options.Durability.ScheduledJobPollingTime = store.Durability.ScheduledJobPollingTime;

        options.PersistMessagesWithPostgresql(store.ConnectionString!, store.WolverineSchema);

        var transport = options.UseRabbitMq(factory =>
        {
            factory.HostName = rabbit.HostName;
            factory.Port = rabbit.Port;
            factory.VirtualHost = rabbit.VirtualHost;
            factory.UserName = rabbit.UserName;
            factory.Password = rabbit.Password ?? string.Empty;
            factory.Ssl.Enabled = rabbit.UseTls;
            factory.Ssl.ServerName = rabbit.HostName;
        });

        // Nothing is received over RabbitMQ (no request/reply): do not declare Wolverine's system reply queue, so the
        // gateway's broker user only needs to publish.
        transport.DisableSystemRequestReplyQueueDeclaration();

        void ConfigureExchange(IRabbitMqBindableExchange exchange)
        {
            exchange.ExchangeType = Wolverine.RabbitMQ.ExchangeType.Topic;
            exchange.IsDurable = true;
            // Events nobody is bound to are retained in a catch-all queue instead of being dropped.
            exchange.Arguments["alternate-exchange"] = rabbit.UnroutedExchangeName;
        }

        if (rabbit.AutoProvision)
        {
            // Development only. In production the topology is declared by infrastructure as code (docs/messaging).
            transport.AutoProvision();
            transport.DeclareQueue(rabbit.UnroutedQueueName, queue =>
            {
                queue.IsDurable = true;
                queue.QueueType = QueueType.quorum;
            });
            transport.DeclareExchange(rabbit.UnroutedExchangeName, exchange =>
            {
                exchange.ExchangeType = Wolverine.RabbitMQ.ExchangeType.Fanout;
                exchange.IsDurable = true;
                exchange.BindQueue(rabbit.UnroutedQueueName);
            });
        }

        // One publishing rule per event type; the routing key is chosen per message (account.{profile}.{catalog}.{action}).
        options.PublishMessage<AccountCreatedIntegrationEvent>().ToRabbitTopics(rabbit.ExchangeName, ConfigureExchange).UseDurableOutbox();
        options.PublishMessage<AccountDisabledIntegrationEvent>().ToRabbitTopics(rabbit.ExchangeName, ConfigureExchange).UseDurableOutbox();
        options.PublishMessage<AccountPasswordChangedIntegrationEvent>().ToRabbitTopics(rabbit.ExchangeName, ConfigureExchange).UseDurableOutbox();
        options.PublishMessage<AccountDeletedIntegrationEvent>().ToRabbitTopics(rabbit.ExchangeName, ConfigureExchange).UseDurableOutbox();
    }

    private static void ThrowIfInvalid(Type optionsType, ValidateOptionsResult result)
    {
        if (result.Failed)
        {
            throw new OptionsValidationException(optionsType.Name, optionsType, result.Failures);
        }
    }
}
