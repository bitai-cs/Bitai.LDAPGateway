namespace Bitai.LDAPGateway.Infrastructure.Messaging.Options;

/// <summary>Connection and topology settings of the RabbitMQ broker that receives the account events.</summary>
public sealed class RabbitMqOptions
{
    public const string SectionName = "RabbitMq";

    /// <summary>
    /// Switches the messaging feature on. It is honoured only in Development, Testing and Staging; in Production
    /// messaging is always on and startup fails when the configuration is not valid.
    /// </summary>
    public bool Enabled { get; set; }

    public string HostName { get; set; } = "localhost";
    public int Port { get; set; } = 5672;
    public string VirtualHost { get; set; } = "/";
    public string UserName { get; set; } = "guest";

    /// <summary>Supply it through an environment variable, user-secrets or a secret manager.</summary>
    public string? Password { get; set; }

    public bool UseTls { get; set; }

    /// <summary>Durable topic exchange owned by the gateway.</summary>
    public string ExchangeName { get; set; } = "bitai.ldapgateway.events";

    /// <summary>Alternate exchange that retains the events no consumer queue is bound to.</summary>
    public string UnroutedExchangeName => ExchangeName + ".unrouted";

    /// <summary>Catch-all quorum queue bound to the alternate exchange.</summary>
    public string UnroutedQueueName => ExchangeName + ".unrouted";

    /// <summary>
    /// Lets the gateway declare the exchanges and the catch-all queue. Meant for Development only: in production
    /// the topology is declared by infrastructure as code (see docs/messaging).
    /// </summary>
    public bool AutoProvision { get; set; }

    /// <summary>The password never appears in logs or exception messages.</summary>
    public override string ToString() =>
        $"RabbitMq {{ Enabled = {Enabled}, Host = {HostName}:{Port}, VirtualHost = {VirtualHost}, User = {UserName}, Password = ***, Tls = {UseTls}, Exchange = {ExchangeName} }}";
}
