using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;
using Bitai.LDAPGateway.Infrastructure.Messaging.Options;

namespace Bitai.LDAPGateway.Infrastructure.Messaging.Intents;

/// <summary>Creates the intent table at startup (idempotent; serialized across instances with an advisory lock).</summary>
/// <remarks>
/// Environments whose application user cannot run DDL set <c>MessageStore:ApplySchemaOnStartup</c> to false and apply
/// docs/messaging/schema.sql beforehand. The Wolverine tables are handled by Wolverine itself.
/// </remarks>
public sealed class MessageStoreSchemaInitializer : IHostedService
{
    // Arbitrary constant shared by every instance of this service.
    private const long AdvisoryLockKey = 7_201_202_001;

    private readonly NpgsqlDataSource _dataSource;
    private readonly MessageStoreOptions _options;
    private readonly ILogger<MessageStoreSchemaInitializer> _logger;

    public MessageStoreSchemaInitializer(NpgsqlDataSource dataSource, IOptions<MessageStoreOptions> options, ILogger<MessageStoreSchemaInitializer> logger)
    {
        _dataSource = dataSource;
        _options = options.Value;
        _logger = logger;
    }

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        if (!_options.ApplySchemaOnStartup)
        {
            _logger.LogInformation("MessageStore:ApplySchemaOnStartup is false: the intent schema must already exist.");
            return;
        }

        // A failure here stops the startup on purpose: without the table no mutation can be recorded.
        await using var connection = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);

        await using (var lockCommand = new NpgsqlCommand("select pg_advisory_xact_lock(@key)", connection, transaction))
        {
            lockCommand.Parameters.AddWithValue("key", AdvisoryLockKey);
            await lockCommand.ExecuteNonQueryAsync(cancellationToken);
        }

        await using (var ddl = new NpgsqlCommand(IntentSchema.CreateScript(_options.Schema), connection, transaction))
        {
            await ddl.ExecuteNonQueryAsync(cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);
        _logger.LogInformation("Intent schema '{Schema}' is ready.", _options.Schema);
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
