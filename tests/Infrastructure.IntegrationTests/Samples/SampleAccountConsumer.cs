using System.Text.Json;
using Npgsql;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;

namespace Bitai.LDAPGateway.Infrastructure.IntegrationTests.Samples;

/// <summary>
/// Reference consumer of the account events, referenced from docs/messaging/consumer-guide.md. It is exercised by
/// <c>ConsumerSampleTests</c>, so what the guide recommends is verified against a real broker and PostgreSQL.
/// </summary>
/// <remarks>
/// What it demonstrates: manual acknowledgement with a prefetch limit; persistent deduplication on <c>eventId</c> inserted
/// in the SAME transaction as the business effect (check-then-process is not enough); ignoring unknown properties; parking
/// events of an unknown schema version in the dead-letter queue instead of guessing; and re-queueing on transient errors.
/// </remarks>
public sealed class SampleAccountConsumer : IAsyncDisposable
{
    public const int SupportedSchemaVersion = 1;

    private readonly NpgsqlDataSource _db;
    private readonly IChannel _channel;
    private readonly string _queue;
    private readonly string _consumerName;
    private readonly string _prefix;
    private string? _consumerTag;

    public SampleAccountConsumer(NpgsqlDataSource db, IChannel channel, string queue, string consumerName, string tablePrefix)
    {
        _db = db;
        _channel = channel;
        _queue = queue;
        _consumerName = consumerName;
        _prefix = tablePrefix;
    }

    /// <summary>Called for each event that is new to this consumer; runs inside the dedup transaction.</summary>
    public Func<JsonElement, NpgsqlConnection, NpgsqlTransaction, Task> Effect { get; set; } = (_, _, _) => Task.CompletedTask;

    public async Task InitializeAsync()
    {
        await using var command = _db.CreateCommand($"""
            create table if not exists {_prefix}_processed_events (
                consumer     text        not null,
                event_id     uuid        not null,
                processed_at timestamptz not null default now(),
                primary key (consumer, event_id));
            create table if not exists {_prefix}_effects (
                event_id uuid primary key, event_type text not null, identifier text not null, origin text not null, verified boolean not null);
            """);
        await command.ExecuteNonQueryAsync();
    }

    public async Task StartAsync()
    {
        await _channel.BasicQosAsync(0, prefetchCount: 10, global: false);   // bounded in-flight work

        var consumer = new AsyncEventingBasicConsumer(_channel);
        consumer.ReceivedAsync += OnReceivedAsync;
        _consumerTag = await _channel.BasicConsumeAsync(_queue, autoAck: false, consumer);
    }

    private async Task OnReceivedAsync(object sender, BasicDeliverEventArgs delivery)
    {
        try
        {
            using var json = JsonDocument.Parse(delivery.Body);
            var root = json.RootElement;

            // An unknown schema version (or no event id) cannot be handled safely: park it for a person, do not retry forever.
            if (!root.TryGetProperty("eventId", out var idProperty) || !idProperty.TryGetGuid(out var eventId)
                || !root.TryGetProperty("schemaVersion", out var version) || version.GetInt32() != SupportedSchemaVersion)
            {
                await _channel.BasicNackAsync(delivery.DeliveryTag, multiple: false, requeue: false);   // -> dead-letter queue
                return;
            }

            await ApplyOnceAsync(eventId, root);
            await _channel.BasicAckAsync(delivery.DeliveryTag, multiple: false);
        }
        catch (JsonException)
        {
            await _channel.BasicNackAsync(delivery.DeliveryTag, multiple: false, requeue: false);       // poison message
        }
        catch (Exception)
        {
            await _channel.BasicNackAsync(delivery.DeliveryTag, multiple: false, requeue: true);        // transient: try again
        }
    }

    /// <summary>The dedup row and the business effect commit together or not at all.</summary>
    public async Task<bool> ApplyOnceAsync(Guid eventId, JsonElement root)
    {
        await using var connection = await _db.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();

        await using (var dedup = new NpgsqlCommand(
            $"insert into {_prefix}_processed_events (consumer, event_id) values (@consumer, @id) on conflict do nothing", connection, transaction))
        {
            dedup.Parameters.AddWithValue("consumer", _consumerName);
            dedup.Parameters.AddWithValue("id", eventId);

            if (await dedup.ExecuteNonQueryAsync() == 0)
            {
                return false;   // a duplicate (at-least-once delivery): acknowledge it and do nothing
            }
        }

        await using (var effect = new NpgsqlCommand(
            $"insert into {_prefix}_effects (event_id, event_type, identifier, origin, verified) values (@id, @type, @identifier, @origin, @verified)", connection, transaction))
        {
            effect.Parameters.AddWithValue("id", eventId);
            effect.Parameters.AddWithValue("type", root.GetProperty("eventType").GetString()!);
            effect.Parameters.AddWithValue("identifier", root.GetProperty("identifier").GetString()!);
            effect.Parameters.AddWithValue("origin", root.GetProperty("origin").GetString()!);
            effect.Parameters.AddWithValue("verified", root.GetProperty("verified").GetBoolean());
            await effect.ExecuteNonQueryAsync();
        }

        await Effect(root, connection, transaction);
        await transaction.CommitAsync();
        return true;
    }

    public string EffectsTable => $"{_prefix}_effects";

    public async ValueTask DisposeAsync()
    {
        if (_consumerTag is not null)
        {
            try { await _channel.BasicCancelAsync(_consumerTag); } catch { /* channel already closed */ }
        }
    }
}
