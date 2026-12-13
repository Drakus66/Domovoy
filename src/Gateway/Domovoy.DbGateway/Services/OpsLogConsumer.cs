// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

using Domovoy.Common.Logging;
using Domovoy.Contracts.Logging;
using Domovoy.Contracts.Messaging;
using Domovoy.DbGateway.Endpoints;
using Domovoy.MessageBus;

using MongoDB.Bson;
using MongoDB.Driver;

namespace Domovoy.DbGateway.Services;

/// <summary>
/// The bus collector of the house journal (plan «логи плагинов» Л2): services that have no way of their own
/// into the database — first of all the plugin supervisor with its plugins' output — send <see cref="OpsLogBatchV1"/>
/// and the records land in <c>ops_logs</c> shaped exactly like Serilog.Sinks.MongoDB 7 writes them, so the
/// Activity Center reads both the same way.
/// <para>The queue is durable and bounded by size: while db-gateway restarts the records wait in the broker;
/// when it is away for long, the oldest go first instead of the broker growing.</para>
/// </summary>
public sealed class OpsLogConsumer : BackgroundService
{
    public const string QueueName = "dbgateway-ops-logs";

    /// <summary>The broker keeps at most this much for the collector — about the size of <c>ops_logs</c> itself.</summary>
    public static readonly QueueLimits QueueLimit = new(MaxLengthBytes: 64L * 1024 * 1024);

    /// <summary>Per-batch and per-field caps: the producer bounds them too, but the journal does not rely on it.</summary>
    public const int MaxRecordsPerBatch = 1000;
    public const int MaxMessageLength = 32 * 1024;
    public const int MaxExceptionLength = 64 * 1024;
    public const int MaxProperties = 32;

    private static readonly TimeSpan[] RetryDelays = { TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(3) };

    private readonly IMessageBus _bus;
    private readonly IMongoDatabase _db;
    private readonly ILogger<OpsLogConsumer> _logger;

    public OpsLogConsumer(IMessageBus bus, IMongoDatabase db, ILogger<OpsLogConsumer> logger)
    {
        _bus = bus;
        _db = db;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await EnsureCappedCollectionAsync(_db, _logger, stoppingToken);

        await _bus.SubscribeAsync<Envelope<OpsLogBatchV1>>(
            QueueName,
            BusTopology.LogsExchange,
            BusTopology.OpsLogKeyPrefix + ".#",
            HandleAsync,
            QueueLimit,
            stoppingToken);
    }

    private async Task HandleAsync(Envelope<OpsLogBatchV1> envelope)
    {
        var records = envelope.Data?.Records;
        if (records is null || records.Count == 0) return;

        var receivedAt = DateTime.UtcNow;
        var docs = records.Take(MaxRecordsPerBatch).Select(r => ToDocument(r, receivedAt)).ToList();
        if (records.Count > MaxRecordsPerBatch)
            _logger.LogWarning("Пачка логов от {Source}: {Count} записей, сохранены первые {Max}",
                envelope.Source, records.Count, MaxRecordsPerBatch);

        var collection = _db.GetCollection<BsonDocument>(SerilogBootstrap.OpsLogCollection);
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                await collection.InsertManyAsync(docs, new InsertManyOptions { IsOrdered = false });
                return;
            }
            catch (Exception ex) when (attempt < RetryDelays.Length)
            {
                // Mongo blinking (restart, failover): wait here — the batch stays unacked in the queue meanwhile.
                _logger.LogWarning(ex, "Пачка логов от {Source} не записана, повтор через {Delay} с",
                    envelope.Source, RetryDelays[attempt].TotalSeconds);
                await Task.Delay(RetryDelays[attempt]);
            }
        }
    }

    /// <summary>
    /// A record as Serilog.Sinks.MongoDB 7 would have written it: <c>UtcTimeStamp</c>, <c>Level</c>,
    /// <c>MessageTemplate.Text</c>, <c>RenderedMessage</c>, <c>Properties</c>; the exception is kept as text,
    /// which <see cref="ActivityEndpoints.ExceptionText"/> reads as is.
    /// </summary>
    public static BsonDocument ToDocument(OpsLogRecordV1 record, DateTime receivedAt)
    {
        var message = Cap(record.Message ?? string.Empty, MaxMessageLength);
        var doc = new BsonDocument
        {
            { "Level", NormalizeLevel(record.Level) },
            { ActivityEndpoints.OpsLogTimeField, TimestampOf(record.Timestamp, receivedAt) },
            { "MessageTemplate", new BsonDocument("Text", message) },
            { "RenderedMessage", message },
        };

        var properties = new BsonDocument();
        foreach (var (key, value) in (record.Properties ?? new Dictionary<string, string>()).Take(MaxProperties))
        {
            var name = SafeFieldName(key);
            if (name.Length > 0 && value is not null) properties[name] = Cap(value, 1024);
        }
        doc["Properties"] = properties;

        if (!string.IsNullOrEmpty(record.Exception)) doc["Exception"] = Cap(record.Exception, MaxExceptionLength);
        return doc;
    }

    /// <summary>
    /// Creates <c>ops_logs</c> capped when it does not exist yet. Inserting into a missing collection would create
    /// an ordinary one — and the Serilog sink only caps a collection it creates itself.
    /// </summary>
    public static async Task EnsureCappedCollectionAsync(IMongoDatabase db, ILogger logger, CancellationToken ct)
    {
        try
        {
            var name = SerilogBootstrap.OpsLogCollection;
            var existing = await (await db.ListCollectionNamesAsync(
                new ListCollectionNamesOptions { Filter = new BsonDocument("name", name) }, ct)).ToListAsync(ct);
            if (existing.Count > 0) return;

            await db.CreateCollectionAsync(name, new CreateCollectionOptions
            {
                Capped = true,
                MaxSize = SerilogBootstrap.OpsLogCappedMaxSizeMb * 1024L * 1024L,
                MaxDocuments = SerilogBootstrap.OpsLogCappedMaxDocuments,
            }, ct);
        }
        catch (MongoCommandException ex) when (ex.Code == 48)
        {
            // NamespaceExists: the Serilog sink created it a moment earlier — capped, as it should be.
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Не удалось проверить коллекцию {Collection}", SerilogBootstrap.OpsLogCollection);
        }
    }

    private static string NormalizeLevel(string? level) =>
        OpsLogLevels.All.FirstOrDefault(l => string.Equals(l, level, StringComparison.OrdinalIgnoreCase))
        ?? OpsLogLevels.Information;

    // A timestamp from a producer's clock is trusted unless it is absurd: then the arrival time is closer to truth.
    private static DateTime TimestampOf(DateTime timestamp, DateTime receivedAt)
    {
        var utc = timestamp.Kind == DateTimeKind.Unspecified
            ? DateTime.SpecifyKind(timestamp, DateTimeKind.Utc)
            : timestamp.ToUniversalTime();
        return utc == default || utc > receivedAt.AddMinutes(5) || utc < receivedAt.AddDays(-7) ? receivedAt : utc;
    }

    private static string SafeFieldName(string key) =>
        new string((key ?? string.Empty).Where(c => c != '.' && c != '$' && !char.IsControl(c)).Take(64).ToArray());

    private static string Cap(string text, int max) =>
        text.Length <= max ? text : text[..max] + " …[обрезано]";
}
