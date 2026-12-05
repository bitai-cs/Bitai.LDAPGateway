using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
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
public sealed partial class SampleAccountConsumer : IAsyncDisposable
{
    /// <summary>Table names cannot be SQL parameters, so the prefix is restricted to plain lowercase identifiers.</summary>
    [GeneratedRegex("^[a-z_][a-z0-9_]{0,40}$")]
    private static partial Regex SafePrefix();

    public const int SupportedSchemaVersion = 1;

    /// <summary>Deliveries whose processing failed and were retried or parked (observable by tests; export it as a metric in a real consumer).</summary>
    public long Failures => Interlocked.Read(ref _failures);

    /// <summary>Deliveries sent to the dead-letter queue by this consumer.</summary>
    public long Parked => Interlocked.Read(ref _parked);

    private long _duplicatesSkipped;
    private long _acknowledged;

    /// <summary>Deliveries recognised as duplicates and skipped without effect (observable by tests).</summary>
    public long DuplicatesSkipped => Interlocked.Read(ref _duplicatesSkipped);

    /// <summary>Deliveries acknowledged to the broker, duplicates included (observable by tests).</summary>
    public long Acknowledged => Interlocked.Read(ref _acknowledged);

    /// <summary>The events this consumer understands. Anything else is parked, never applied.</summary>
    public static readonly IReadOnlySet<string> SupportedEventTypes = new HashSet<string>(StringComparer.Ordinal)
    {
        "AccountCreated", "AccountDisabled", "AccountPasswordChanged", "AccountDeleted"
    };

    /// <summary>Attempts before a failing event is dead-lettered (the first delivery is attempt 1).</summary>
    public const int MaxAttempts = 4;


    private readonly NpgsqlDataSource _db;
    private readonly IChannel _channel;
    private readonly string _queue;
    private readonly string _consumerName;
    private readonly string _prefix;
    private readonly ILogger _logger;
    private long _failures;
    private long _parked;
    private string? _consumerTag;

    public SampleAccountConsumer(NpgsqlDataSource db, IChannel channel, string queue, string consumerName, string tablePrefix, ILogger? logger = null)
    {
        _logger = logger ?? NullLogger.Instance;
        _db = db;
        _channel = channel;
        _queue = queue;
        _consumerName = consumerName;
        ArgumentException.ThrowIfNullOrEmpty(tablePrefix);
        if (!SafePrefix().IsMatch(tablePrefix))
        {
            throw new ArgumentException("The table prefix must be a lowercase SQL identifier ([a-z_][a-z0-9_]*, at most 41 characters).", nameof(tablePrefix));
        }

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
                consumer text not null, event_id uuid not null, event_type text not null, identifier text not null, origin text not null, verified boolean not null,
                primary key (consumer, event_id));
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
                Park("it has no valid event id or an unsupported schema version");
                await _channel.BasicNackAsync(delivery.DeliveryTag, multiple: false, requeue: false);   // -> dead-letter queue
                return;
            }

            // Same schema version does not mean a supported event: check the type and the fields the effect reads.
            if (!IsSupported(root))
            {
                Park("its event type or fields are not supported");
                await _channel.BasicNackAsync(delivery.DeliveryTag, multiple: false, requeue: false);
                return;
            }

            await ApplyOnceAsync(eventId, root);
            await _channel.BasicAckAsync(delivery.DeliveryTag, multiple: false);
            Interlocked.Increment(ref _acknowledged);
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException or FormatException)
        {
            // Malformed or incomplete payload: retrying cannot fix it, so park it right away.
            Interlocked.Increment(ref _failures);
            Interlocked.Increment(ref _parked);
            _logger.LogError("An event on queue {Queue} is malformed ({ExceptionType}) and was sent to the dead-letter queue.", _queue, ex.GetType().Name);
            await _channel.BasicNackAsync(delivery.DeliveryTag, multiple: false, requeue: false);
        }
        catch (Exception ex)
        {
            // Transient failure (database, network): try again, but a bounded number of times. Quorum queues put the number
            // of previous redeliveries in the x-delivery-count header; when it is exhausted the message goes to the DLQ.
            var redeliveries = DeliveryCount(delivery);
            var retry = redeliveries + 1 < MaxAttempts;
            Interlocked.Increment(ref _failures);
            if (!retry) Interlocked.Increment(ref _parked);

            // Only the exception TYPE and counters are logged: messages can carry identifiers, and so can the payload. Never log either.
            _logger.Log(retry ? LogLevel.Warning : LogLevel.Error,
                "Processing an event on queue {Queue} failed ({ExceptionType}), attempt {Attempt} of {MaxAttempts}; {Outcome}.",
                _queue, ex.GetType().Name, redeliveries + 1, MaxAttempts, retry ? "it will be retried" : "it was sent to the dead-letter queue");
            await _channel.BasicNackAsync(delivery.DeliveryTag, multiple: false, requeue: retry);
        }
    }

    private void Park(string reason)
    {
        Interlocked.Increment(ref _parked);
        _logger.LogError("An event on queue {Queue} was sent to the dead-letter queue: {Reason}.", _queue, reason);
    }

    /// <summary>
    /// Redeliveries so far. Quorum queues report them in a header whose name depends on the broker version
    /// (<c>x-delivery-count</c> up to 3.x, <c>x-acquired-count</c> in RabbitMQ 4 for returned messages); a message
    /// delivered for the first time has neither.
    /// </summary>
    private static long DeliveryCount(BasicDeliverEventArgs delivery)
    {
        foreach (var name in new[] { "x-delivery-count", "x-acquired-count" })
        {
            if (delivery.BasicProperties.Headers?.TryGetValue(name, out var value) == true)
            {
                return Convert.ToInt64(value, System.Globalization.CultureInfo.InvariantCulture);
            }
        }

        return 0;
    }

    /// <summary>True when the payload is an event this consumer knows and carries what the effect needs, with the right types.</summary>
    public static bool IsSupported(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object) return false;

        static bool Text(JsonElement e, string name, out string value)
        {
            value = e.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.String ? p.GetString()! : "";
            return value.Length > 0;
        }

        return Text(root, "eventType", out var type) && SupportedEventTypes.Contains(type)
            && Text(root, "identifier", out _)
            && Text(root, "origin", out var origin) && origin is "Direct" or "Reconciled"
            && root.TryGetProperty("verified", out var verified) && verified.ValueKind is JsonValueKind.True or JsonValueKind.False;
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
                Interlocked.Increment(ref _duplicatesSkipped);
                return false;   // a duplicate (at-least-once delivery): acknowledge it and do nothing
            }
        }

        await using (var effect = new NpgsqlCommand(
            $"insert into {_prefix}_effects (consumer, event_id, event_type, identifier, origin, verified) values (@consumer, @id, @type, @identifier, @origin, @verified)", connection, transaction))
        {
            effect.Parameters.AddWithValue("consumer", _consumerName);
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

    /// <summary>
    /// Deletes dedup records older than <paramref name="retention"/> and returns how many. Run it periodically (a timer or a scheduled job).
    /// </summary>
    /// <remarks>
    /// The retention must be LONGER than the longest time a copy of an event can still arrive: the replay horizon (unrouted-queue
    /// retention, your dead-letter retention, the gateway's restore window) plus the broker's redelivery time. A record removed too early
    /// lets a late duplicate apply its effect twice. Only the dedup records are pruned, never the business data.
    /// </remarks>
    public async Task<int> PurgeProcessedAsync(TimeSpan retention)
    {
        if (retention <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(retention), "The retention must be positive.");

        await using var command = _db.CreateCommand($"delete from {_prefix}_processed_events where consumer = @consumer and processed_at < now() - make_interval(secs => @seconds)");
        command.Parameters.AddWithValue("consumer", _consumerName);
        command.Parameters.AddWithValue("seconds", retention.TotalSeconds);
        return await command.ExecuteNonQueryAsync();
    }

    public string ProcessedTable => $"{_prefix}_processed_events";

    public string EffectsTable => $"{_prefix}_effects";

    public async ValueTask DisposeAsync()
    {
        if (_consumerTag is not null)
        {
            try { await _channel.BasicCancelAsync(_consumerTag); } catch { /* channel already closed */ }
        }
    }
}
