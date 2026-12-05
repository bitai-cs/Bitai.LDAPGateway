using System.Text.RegularExpressions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace Bitai.LDAPGateway.Infrastructure.Messaging.Options;

/// <summary>Validates the broker settings. Messages never include the password.</summary>
public sealed partial class RabbitMqOptionsValidator : IValidateOptions<RabbitMqOptions>
{
    private readonly IHostEnvironment _environment;

    public RabbitMqOptionsValidator(IHostEnvironment environment) => _environment = environment;

    [GeneratedRegex(@"^[A-Za-z0-9._-]{1,200}$")]
    private static partial Regex NamePattern();

    public ValidateOptionsResult Validate(string? name, RabbitMqOptions options)
    {
        var failures = new List<string>();

        if (string.IsNullOrWhiteSpace(options.HostName)) failures.Add("RabbitMq:HostName is required.");
        if (options.Port is < 1 or > 65535) failures.Add("RabbitMq:Port must be between 1 and 65535.");
        if (string.IsNullOrWhiteSpace(options.VirtualHost)) failures.Add("RabbitMq:VirtualHost is required.");
        if (string.IsNullOrWhiteSpace(options.UserName)) failures.Add("RabbitMq:UserName is required.");
        if (!NamePattern().IsMatch(options.ExchangeName ?? string.Empty))
            failures.Add("RabbitMq:ExchangeName must contain only letters, digits, '.', '_' or '-' (max 200).");

        if (_environment.IsProduction())
        {
            if (string.IsNullOrWhiteSpace(options.Password))
                failures.Add("RabbitMq:Password is required in Production. Supply it through an environment variable or a secret manager.");
            if (options.AutoProvision)
                failures.Add("RabbitMq:AutoProvision must be false in Production: the topology is declared by infrastructure as code.");
            if (!options.UseTls)
                failures.Add("RabbitMq:UseTls must be true in Production.");
        }

        return failures.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(failures);
    }
}

/// <summary>Validates the message store settings. Messages never include the connection string.</summary>
public sealed partial class MessageStoreOptionsValidator : IValidateOptions<MessageStoreOptions>
{
    public ValidateOptionsResult Validate(string? name, MessageStoreOptions options)
    {
        var failures = new List<string>();

        if (string.IsNullOrWhiteSpace(options.ConnectionString))
            failures.Add("MessageStore:ConnectionString is required when messaging is enabled. Supply it through an environment variable or a secret manager.");

        // The schema names are interpolated into SQL text, so they must be plain lower-case identifiers.
        if (!Intents.SqlIdentifier.IsValid(options.Schema))
            failures.Add("MessageStore:Schema must be a lower-case identifier ([a-z_][a-z0-9_]*, max 63).");
        if (!Intents.SqlIdentifier.IsValid(options.WolverineSchema))
            failures.Add("MessageStore:WolverineSchema must be a lower-case identifier ([a-z_][a-z0-9_]*, max 63).");
        if (string.Equals(options.Schema, options.WolverineSchema, StringComparison.Ordinal))
            failures.Add("MessageStore:Schema and MessageStore:WolverineSchema must be different.");

        if (options.IntentLease < TimeSpan.FromSeconds(10))
            failures.Add("MessageStore:IntentLease must be at least 10 seconds.");
        if (options.CommandTimeoutSeconds is < 1 or > 60)
            failures.Add("MessageStore:CommandTimeoutSeconds must be between 1 and 60.");

        var breaker = options.CircuitBreaker;
        if (breaker.MaxRows < 1) failures.Add("MessageStore:CircuitBreaker:MaxRows must be positive.");
        if (breaker.MaxSizeMegabytes < 1) failures.Add("MessageStore:CircuitBreaker:MaxSizeMegabytes must be positive.");
        if (breaker.MaxOldestAge <= TimeSpan.Zero) failures.Add("MessageStore:CircuitBreaker:MaxOldestAge must be positive.");
        if (breaker.RecoveryRatio is <= 0 or >= 1) failures.Add("MessageStore:CircuitBreaker:RecoveryRatio must be between 0 and 1 (exclusive).");
        if (breaker.RefreshInterval < TimeSpan.FromSeconds(1)) failures.Add("MessageStore:CircuitBreaker:RefreshInterval must be at least 1 second.");

        var health = options.Health;
        if (health.DegradedRows < 1 || health.UnhealthyRows <= health.DegradedRows)
            failures.Add("MessageStore:Health row thresholds must be positive and UnhealthyRows greater than DegradedRows.");
        if (health.DegradedOldestAge <= TimeSpan.Zero || health.UnhealthyOldestAge <= health.DegradedOldestAge)
            failures.Add("MessageStore:Health age thresholds must be positive and UnhealthyOldestAge greater than DegradedOldestAge.");

        var durability = options.Durability;
        if (durability.RecoveryBatchSize < 1 || durability.StoreOutgoingBatchSize < 1)
            failures.Add("MessageStore:Durability batch sizes must be positive.");
        if (durability.ScheduledJobPollingTime < TimeSpan.FromMilliseconds(100))
            failures.Add("MessageStore:Durability:ScheduledJobPollingTime must be at least 100 ms.");

        var reconciler = options.Reconciler;
        if (reconciler.BatchSize is < 1 or > 1000) failures.Add("MessageStore:Reconciler:BatchSize must be between 1 and 1000.");
        if (reconciler.PollInterval < TimeSpan.FromSeconds(1)) failures.Add("MessageStore:Reconciler:PollInterval must be at least 1 second.");
        if (reconciler.MaxIdleInterval < reconciler.PollInterval) failures.Add("MessageStore:Reconciler:MaxIdleInterval must not be shorter than PollInterval.");
        if (reconciler.Lease < TimeSpan.FromSeconds(5)) failures.Add("MessageStore:Reconciler:Lease must be at least 5 seconds.");
        if (reconciler.OrphanAge < TimeSpan.Zero) failures.Add("MessageStore:Reconciler:OrphanAge must not be negative.");
        if (reconciler.AlertAfterAttempts < 1) failures.Add("MessageStore:Reconciler:AlertAfterAttempts must be positive.");
        if (reconciler.MaxRetryDelay < TimeSpan.FromSeconds(1)) failures.Add("MessageStore:Reconciler:MaxRetryDelay must be at least 1 second.");
        if (reconciler.Retention < TimeSpan.FromDays(1)) failures.Add("MessageStore:Reconciler:Retention must be at least 1 day.");
        if (reconciler.RetentionInterval < TimeSpan.FromMinutes(1)) failures.Add("MessageStore:Reconciler:RetentionInterval must be at least 1 minute.");
        if (reconciler.DirectoryTimeoutSeconds is < 1 or > 120) failures.Add("MessageStore:Reconciler:DirectoryTimeoutSeconds must be between 1 and 120.");
        if (reconciler.CreateClockSkew < TimeSpan.Zero) failures.Add("MessageStore:Reconciler:CreateClockSkew must not be negative.");
        if (reconciler.CreateAmbiguousWindow < reconciler.CreateClockSkew)
            failures.Add("MessageStore:Reconciler:CreateAmbiguousWindow must not be shorter than CreateClockSkew.");
        // The lease must cover one directory check, otherwise another instance would take the intent mid-check.
        if (reconciler.Lease <= TimeSpan.FromSeconds(reconciler.DirectoryTimeoutSeconds))
            failures.Add("MessageStore:Reconciler:Lease must be longer than DirectoryTimeoutSeconds.");

        return failures.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(failures);
    }
}
