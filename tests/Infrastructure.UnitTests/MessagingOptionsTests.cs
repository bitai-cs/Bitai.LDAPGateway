using Bitai.LDAPGateway.Infrastructure.Messaging;
using Bitai.LDAPGateway.Infrastructure.Messaging.Health;
using Bitai.LDAPGateway.Infrastructure.Messaging.Options;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;

namespace Bitai.LDAPGateway.Infrastructure.UnitTests;

public sealed class MessagingOptionsTests
{
    private const string Secret = "LeakCheck-9f3a!";

    private sealed class Env(string name) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = name;
        public string ApplicationName { get; set; } = "test";
        public string ContentRootPath { get; set; } = ".";
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }

    private static RabbitMqOptions ValidRabbit() => new() { Enabled = true, Password = Secret, UseTls = true };
    private static MessageStoreOptions ValidStore() => new() { ConnectionString = $"Host=db;Database=x;Username=u;Password={Secret}" };

    // Feature switch

    [Theory]
    [InlineData("Development", "true", true)]
    [InlineData("Development", "false", false)]
    [InlineData("Testing", null, false)]
    [InlineData("Staging", "true", true)]
    [InlineData("Production", "false", true)]   // not evaluated in Production: always on
    [InlineData("Production", null, true)]
    public void TheFeatureIsAlwaysOnInProduction_AndSwitchableElsewhere(string environment, string? enabled, bool expected)
    {
        var values = new Dictionary<string, string?> { ["RabbitMq:Enabled"] = enabled };
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(values).Build();

        Assert.Equal(expected, MessagingFeature.From(configuration, new Env(environment)).Enabled);
    }

    // RabbitMQ options

    [Fact]
    public void ValidRabbitOptions_Pass() =>
        Assert.True(new RabbitMqOptionsValidator(new Env("Production")).Validate(null, ValidRabbit()).Succeeded);

    [Fact]
    public void Production_RequiresPasswordTlsAndNoAutoProvision()
    {
        var options = new RabbitMqOptions { Enabled = true, AutoProvision = true };

        var result = new RabbitMqOptionsValidator(new Env("Production")).Validate(null, options);

        Assert.True(result.Failed);
        Assert.Contains("Password", result.FailureMessage);
        Assert.Contains("AutoProvision", result.FailureMessage);
        Assert.Contains("UseTls", result.FailureMessage);
    }

    [Fact]
    public void Development_AllowsAutoProvisionWithoutPasswordOrTls()
    {
        var options = new RabbitMqOptions { Enabled = true, AutoProvision = true, UserName = "tester" };

        Assert.True(new RabbitMqOptionsValidator(new Env("Development")).Validate(null, options).Succeeded);
    }

    [Theory]
    [InlineData("bad name")]
    [InlineData("a/b")]
    [InlineData("")]
    public void AnInvalidExchangeName_Fails(string exchange)
    {
        var options = ValidRabbit();
        options.ExchangeName = exchange;

        Assert.True(new RabbitMqOptionsValidator(new Env("Production")).Validate(null, options).Failed);
    }

    [Fact]
    public void RabbitOptions_ToString_NeverShowsThePassword()
    {
        Assert.DoesNotContain(Secret, ValidRabbit().ToString());
    }

    [Fact]
    public void ValidationFailures_NeverEchoTheSecrets()
    {
        var rabbit = ValidRabbit();
        rabbit.Port = 0;
        var store = ValidStore();
        store.Schema = "Bad Schema";

        var rabbitResult = new RabbitMqOptionsValidator(new Env("Production")).Validate(null, rabbit);
        var storeResult = new MessageStoreOptionsValidator().Validate(null, store);

        Assert.DoesNotContain(Secret, rabbitResult.FailureMessage);
        Assert.DoesNotContain(Secret, storeResult.FailureMessage);
    }

    // Message store options

    [Fact]
    public void ValidStoreOptions_Pass() =>
        Assert.True(new MessageStoreOptionsValidator().Validate(null, ValidStore()).Succeeded);

    [Fact]
    public void ReconcilerDefaults_AreValid_AndTheLeaseCoversOneDirectoryCheck()
    {
        var defaults = new ReconcilerOptions();
        Assert.True(defaults.Lease > TimeSpan.FromSeconds(defaults.DirectoryTimeoutSeconds));
        Assert.Equal(TimeSpan.FromDays(7), defaults.Retention);
        Assert.Equal(TimeSpan.FromMinutes(2), defaults.OrphanAge);
        Assert.True(new MessageStoreOptionsValidator().Validate(null, ValidStore()).Succeeded);
    }

    [Theory]
    [InlineData("BatchSize", 0)]
    [InlineData("BatchSize", 5000)]
    [InlineData("DirectoryTimeoutSeconds", 0)]
    [InlineData("DirectoryTimeoutSeconds", 60)]   // not shorter than the 30 s lease
    [InlineData("AlertAfterAttempts", 0)]
    public void InvalidReconcilerNumbers_Fail(string property, int value)
    {
        var options = ValidStore();
        typeof(ReconcilerOptions).GetProperty(property)!.SetValue(options.Reconciler, value);

        var result = new MessageStoreOptionsValidator().Validate(null, options);

        Assert.True(result.Failed);
        Assert.Contains(result.Failures!, f => f.Contains("Reconciler"));
    }

    [Fact]
    public void InvalidReconcilerTimes_Fail()
    {
        foreach (var change in new Action<ReconcilerOptions>[]
        {
            o => o.PollInterval = TimeSpan.Zero,
            o => o.MaxIdleInterval = o.PollInterval - TimeSpan.FromMilliseconds(1),
            o => o.Lease = TimeSpan.FromSeconds(1),
            o => o.OrphanAge = TimeSpan.FromSeconds(-1),
            o => o.Retention = TimeSpan.FromHours(1),
            o => o.RetentionInterval = TimeSpan.FromSeconds(5),
            o => o.MaxRetryDelay = TimeSpan.Zero,
            o => o.CreateClockSkew = TimeSpan.FromSeconds(-1),
            o => o.CreateAmbiguousWindow = o.CreateClockSkew - TimeSpan.FromSeconds(1)
        })
        {
            var options = ValidStore();
            change(options.Reconciler);
            Assert.True(new MessageStoreOptionsValidator().Validate(null, options).Failed);
        }
    }

    [Fact]
    public void StoreOptions_RequireAConnectionString()
    {
        var result = new MessageStoreOptionsValidator().Validate(null, new MessageStoreOptions());

        Assert.True(result.Failed);
        Assert.Contains("ConnectionString", result.FailureMessage);
    }

    [Theory]
    [InlineData("ldapgateway; drop table x")]
    [InlineData("Upper")]
    [InlineData("1abc")]
    [InlineData("a-b")]
    [InlineData("")]
    public void SchemaNames_AreRestrictedToPlainIdentifiers_BecauseTheyAreInterpolatedIntoSql(string schema)
    {
        var options = ValidStore();
        options.Schema = schema;

        Assert.True(new MessageStoreOptionsValidator().Validate(null, options).Failed);

        options = ValidStore();
        options.WolverineSchema = schema;
        Assert.True(new MessageStoreOptionsValidator().Validate(null, options).Failed);
    }

    [Fact]
    public void TheTwoSchemasMustDiffer()
    {
        var options = ValidStore();
        options.WolverineSchema = options.Schema;

        Assert.True(new MessageStoreOptionsValidator().Validate(null, options).Failed);
    }

    [Fact]
    public void ThresholdsMustBeCoherent()
    {
        var options = ValidStore();
        options.CircuitBreaker.RecoveryRatio = 1;
        options.Health.UnhealthyRows = options.Health.DegradedRows;
        options.Health.UnhealthyOldestAge = TimeSpan.FromSeconds(1);
        options.IntentLease = TimeSpan.FromSeconds(1);
        options.CommandTimeoutSeconds = 0;

        var message = new MessageStoreOptionsValidator().Validate(null, options).FailureMessage;

        Assert.Contains("RecoveryRatio", message);
        Assert.Contains("row thresholds", message);
        Assert.Contains("age thresholds", message);
        Assert.Contains("IntentLease", message);
        Assert.Contains("CommandTimeoutSeconds", message);
    }

    [Fact]
    public void StoreOptions_ToString_NeverShowsTheConnectionString()
    {
        Assert.DoesNotContain(Secret, ValidStore().ToString());
        Assert.DoesNotContain("Host=db", ValidStore().ToString());
    }

    [Fact]
    public void TheDefaults_MatchTheValuesMeasuredInTheSpikes()
    {
        var options = new MessageStoreOptions();

        Assert.Equal(250_000, options.CircuitBreaker.MaxRows);
        Assert.Equal(500, options.CircuitBreaker.MaxSizeMegabytes);
        Assert.Equal(TimeSpan.FromMinutes(60), options.CircuitBreaker.MaxOldestAge);
        Assert.Equal(5000, options.Durability.RecoveryBatchSize);
        Assert.Equal(1000, options.Durability.StoreOutgoingBatchSize);
        Assert.Equal(TimeSpan.FromSeconds(1), options.Durability.ScheduledJobPollingTime);
        Assert.Equal(TimeSpan.FromSeconds(60), options.IntentLease);
    }

    // Circuit breaker policy

    private static OutboxLimitsOptions Limits() => new() { MaxRows = 1000, MaxSizeMegabytes = 10, MaxOldestAge = TimeSpan.FromMinutes(10), RecoveryRatio = 0.5 };

    [Theory]
    [InlineData(999, 0, 0, false)]
    [InlineData(1000, 0, 0, true)]                       // rows
    [InlineData(0, 10L * 1024 * 1024, 0, true)]          // size
    [InlineData(0, 0, 600, true)]                        // oldest age (seconds)
    [InlineData(0, 0, 599, false)]
    public void TheBreakerOpensAtTheLimit(long rows, long sizeBytes, int ageSeconds, bool expectedOpen)
    {
        Assert.Equal(expectedOpen, CircuitBreakerPolicy.Evaluate(false, rows, sizeBytes, TimeSpan.FromSeconds(ageSeconds), Limits()));
    }

    [Theory]
    [InlineData(600, 0, 0, true)]      // still above half of the row limit
    [InlineData(499, 0, 0, false)]     // below half: closes
    [InlineData(0, 0, 301, true)]      // age still above half
    [InlineData(0, 6L * 1024 * 1024, 0, true)]
    public void TheBreakerClosesOnlyBelowTheRecoveryFraction(long rows, long sizeBytes, int ageSeconds, bool expectedOpen)
    {
        Assert.Equal(expectedOpen, CircuitBreakerPolicy.Evaluate(true, rows, sizeBytes, TimeSpan.FromSeconds(ageSeconds), Limits()));
    }

    [Fact]
    public void ADisabledBreakerNeverOpens()
    {
        var limits = Limits();
        limits.Enabled = false;

        Assert.False(CircuitBreakerPolicy.Evaluate(false, 10_000_000, long.MaxValue, TimeSpan.FromDays(9), limits));
        Assert.False(CircuitBreakerPolicy.Evaluate(true, 10_000_000, long.MaxValue, TimeSpan.FromDays(9), limits));
    }

    [Fact]
    public void AnUnknownAge_DoesNotOpenTheBreakerByItself()
    {
        Assert.False(CircuitBreakerPolicy.Evaluate(false, 1, 1, null, Limits()));
    }

    // Oldest age derived from the Wolverine envelope id (spike S4)

    [Fact]
    public void TheEnvelopeIdPrefix_IsDecodedAsCreationTicks()
    {
        // 08df51bc91d59a96 = 639319542452296342 ticks = 2026-12-04T04:10:45.2296342Z (value observed in the spike).
        var id = Guid.Parse("08df51bc-91d5-9a96-94e7-0b6bbbe80000");
        var now = new DateTime(2026, 12, 4, 4, 11, 45, 229, DateTimeKind.Utc).AddTicks(6342);
        var warned = false;

        var age = OutboxBacklogMonitor.AgeFromEnvelopeId(id, now, ref warned);

        Assert.Equal(TimeSpan.FromSeconds(60), age);
        Assert.False(warned);
    }

    [Fact]
    public void AnIdThatIsNotATimestamp_GivesUnknownAge_AndWarnsOnce()
    {
        var warned = false;

        Assert.Null(OutboxBacklogMonitor.AgeFromEnvelopeId(Guid.Parse("f47ac10b-58cc-4372-a567-0e02b2c3d479"), DateTime.UtcNow, ref warned));
        Assert.True(warned);
    }

    [Fact]
    public void AnEnvelopeFromTheFutureClockSkew_IsZeroAge()
    {
        var created = new DateTime(2026, 12, 4, 4, 10, 45, DateTimeKind.Utc);
        var id = Guid.Parse($"{created.Ticks:x16}94e70b6bbbe80000".Insert(8, "-").Insert(13, "-").Insert(18, "-").Insert(23, "-"));
        var warned = false;

        var age = OutboxBacklogMonitor.AgeFromEnvelopeId(id, created.AddSeconds(-2), ref warned);

        Assert.Equal(TimeSpan.Zero, age);
    }
}

public sealed class SqlIdentifierTests
{
    [Theory]
    [InlineData("ldapgateway", "\"ldapgateway\"")]
    [InlineData("s_1a2b", "\"s_1a2b\"")]
    public void APlainIdentifier_IsQuoted(string name, string expected) =>
        Assert.Equal(expected, Bitai.LDAPGateway.Infrastructure.Messaging.Intents.SqlIdentifier.Quote(name));

    [Theory]
    [InlineData("")]
    [InlineData("Upper")]
    [InlineData("a b")]
    [InlineData("a;drop table x")]
    [InlineData("a\"b")]
    [InlineData("a.b")]
    [InlineData("1abc")]
    public void AnythingElse_IsRejected_NeverEscaped(string name)
    {
        Assert.False(Bitai.LDAPGateway.Infrastructure.Messaging.Intents.SqlIdentifier.IsValid(name));
        Assert.Throws<ArgumentException>(() => Bitai.LDAPGateway.Infrastructure.Messaging.Intents.SqlIdentifier.Quote(name));
    }

    [Fact]
    public void ATableIsQualifiedWithItsSchema() =>
        Assert.Equal("\"ldapgateway\".\"ldap_operation_intent\"", Bitai.LDAPGateway.Infrastructure.Messaging.Intents.SqlIdentifier.Qualify("ldapgateway", "ldap_operation_intent"));
}
