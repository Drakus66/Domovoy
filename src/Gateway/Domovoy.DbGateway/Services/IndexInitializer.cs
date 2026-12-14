// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

using System.Collections.Concurrent;

using Domovoy.DbGateway.Config;
using Domovoy.DbGateway.Endpoints;
using Domovoy.DbGateway.Stores.Mongo;

using Microsoft.Extensions.Options;

using MongoDB.Bson;
using MongoDB.Driver;

namespace Domovoy.DbGateway.Services;

/// <summary>
/// Every secondary index of the gateway's database, in one list, and the one place that creates them: at startup
/// (retried until Mongo answers) and after a restore, which brings collections back with their <c>_id</c> index
/// only. The time-series collections are made first (<see cref="TimeSeriesInitializer"/>): an index build on a
/// missing collection would create it as an ordinary one.
/// <para>Creating an index that already exists with the same keys and options is a no-op on the server, so the
/// whole list is simply applied every time. A failure that is not about reaching Mongo (an index the server
/// refuses) is logged once and not retried.</para>
/// </summary>
public sealed class IndexInitializer : BackgroundService
{
    /// <summary>One index: its collection, keys and options. <paramref name="RequireExisting"/> — built only on a
    /// collection that already exists (see <see cref="MlTaskEndpoints"/>: its seed probes for the collection).</summary>
    public sealed record IndexSpec(
        string Collection, BsonDocument Keys, CreateIndexOptions? Options = null, bool RequireExisting = false);

    private static BsonDocument ByTime(string? field) => field is null
        ? new BsonDocument("Timestamp", -1)
        : new BsonDocument { { field, 1 }, { "Timestamp", -1 } };

    public static readonly IReadOnlyList<IndexSpec> Specs = new[]
    {
        // Event-log: /api/events filters, the diary miner (Meta.Kind + window) and the oldest-event probe (3I).
        new IndexSpec(TimeSeriesInitializer.DeviceEventsCollection, ByTime("Meta.DeviceId")),
        new IndexSpec(TimeSeriesInitializer.DeviceEventsCollection, ByTime("Meta.ZoneId")),
        new IndexSpec(TimeSeriesInitializer.DeviceEventsCollection, ByTime("CapabilityId")),
        new IndexSpec(TimeSeriesInitializer.DeviceEventsCollection, ByTime("Meta.Kind")),
        new IndexSpec(TimeSeriesInitializer.DeviceEventsCollection, ByTime(null)),

        // Telemetry: /api/telemetry and the rollups.
        new IndexSpec(TimeSeriesInitializer.SensorReadingsCollection, ByTime("Meta.DeviceId")),
        new IndexSpec(TimeSeriesInitializer.SensorReadingsCollection, ByTime("Meta.ZoneId")),
        new IndexSpec(TimeSeriesInitializer.SensorReadingsCollection, ByTime("Meta.CapabilityId")),

        // Automation and control-block run history: per rule/block and by time window (Activity Center).
        new IndexSpec(AutomationEndpoints.HistoryCollection, ByTime("RuleId")),
        new IndexSpec(AutomationEndpoints.HistoryCollection, ByTime(null)),
        new IndexSpec(Models.BlockHistory.Collection, ByTime("BlockId")),
        new IndexSpec(Models.BlockHistory.Collection, ByTime(null)),

        // House diary feed, newest first.
        new IndexSpec(HomeStoryEndpoints.Collection, new BsonDocument("Date", -1)),

        // One training task per target, also under concurrent writes (the 409 comes from the app-level check).
        new IndexSpec(MlTaskEndpoints.Collection, new BsonDocument("TargetKey", 1),
            new CreateIndexOptions { Unique = true }, RequireExisting: true),

        // ML activity journal expires by itself.
        new IndexSpec(MlActivityEndpoints.Collection, new BsonDocument("Timestamp", 1),
            new CreateIndexOptions { ExpireAfter = TimeSpan.FromDays(MlActivityEndpoints.RetentionDays) }),

        // Assistant tokens are looked up by the secret's hash; two tokens never share one.
        new IndexSpec(MongoAssistantTokenStore.Collection, new BsonDocument("SecretHash", 1),
            new CreateIndexOptions { Unique = true, Name = "secret_hash" }),

        // Firmware inventory is looked up by device.
        new IndexSpec(MongoFirmwareStore.Collection, new BsonDocument("DeviceIds", 1),
            new CreateIndexOptions { Name = "device_ids" }),
    };

    /// <summary>Collections whose indexes <see cref="EnsureCollectionAsync"/> already made, per database.</summary>
    private static readonly ConcurrentDictionary<string, bool> Ensured = new(StringComparer.Ordinal);

    private readonly IMongoDatabase _db;
    private readonly TelemetryOptions _telemetry;
    private readonly ILogger<IndexInitializer> _logger;

    public IndexInitializer(IMongoDatabase db, IOptions<TelemetryOptions> telemetry, ILogger<IndexInitializer> logger)
    {
        _db = db;
        _telemetry = telemetry.Value;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        for (var attempt = 0; !stoppingToken.IsCancellationRequested; attempt++)
        {
            try
            {
                if (await EnsureAllAsync(_db, _logger, _telemetry.RawRetentionDays, stoppingToken)) return;
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                _logger.LogWarning(ex, "Database collections/indexes not ensured yet, will retry");
            }

            try { await Task.Delay(TimeSpan.FromSeconds(Math.Min(60, Math.Pow(2, attempt))), stoppingToken); }
            catch (OperationCanceledException) { return; }
        }
    }

    /// <summary>
    /// Make the time-series collections (and apply the telemetry retention when <paramref name="rawRetentionDays"/>
    /// is given), then every index of <see cref="Specs"/>. True when nothing is left to retry; throws when Mongo
    /// cannot be reached for the collections.
    /// </summary>
    public static async Task<bool> EnsureAllAsync(
        IMongoDatabase db, ILogger logger, int? rawRetentionDays, CancellationToken ct = default)
    {
        foreach (var key in Ensured.Keys.Where(k => k.StartsWith(Prefix(db), StringComparison.Ordinal)))
            Ensured.TryRemove(key, out _);

        await TimeSeriesInitializer.EnsureCollectionsAsync(db, logger, rawRetentionDays, ct);

        var existing = (await (await db.ListCollectionNamesAsync(cancellationToken: ct)).ToListAsync(ct))
            .ToHashSet(StringComparer.Ordinal);
        var complete = true;
        foreach (var spec in Specs)
        {
            if (spec.RequireExisting && !existing.Contains(spec.Collection)) continue;
            complete &= await TryCreateAsync(db, spec, logger, ct);
        }
        return complete;
    }

    /// <summary>
    /// The indexes of one collection, for a write path that may have just created it (<see cref="IndexSpec.RequireExisting"/>).
    /// Cheap after the first success: the outcome is remembered until the next <see cref="EnsureAllAsync"/>.
    /// </summary>
    public static async Task EnsureCollectionAsync(IMongoDatabase db, string collection, ILogger logger, CancellationToken ct = default)
    {
        var key = Prefix(db) + collection;
        if (Ensured.ContainsKey(key)) return;

        var complete = true;
        foreach (var spec in Specs.Where(s => s.Collection == collection))
            complete &= await TryCreateAsync(db, spec, logger, ct);
        if (complete) Ensured[key] = true;
    }

    private static string Prefix(IMongoDatabase db) => db.DatabaseNamespace.DatabaseName + "/";

    /// <summary>False when Mongo could not be reached (worth another try); true otherwise.</summary>
    private static async Task<bool> TryCreateAsync(IMongoDatabase db, IndexSpec spec, ILogger logger, CancellationToken ct)
    {
        try
        {
            await db.GetCollection<BsonDocument>(spec.Collection).Indexes.CreateOneAsync(
                new CreateIndexModel<BsonDocument>(spec.Keys, spec.Options), cancellationToken: ct);
            return true;
        }
        catch (Exception ex) when (BusWrites.IsTransient(ex))
        {
            logger.LogWarning(ex, "Index {Keys} on {Collection} not created yet — Mongo unavailable", spec.Keys, spec.Collection);
            return false;
        }
        catch (MongoException ex)
        {
            logger.LogWarning(ex, "Index {Keys} on {Collection} refused by the server", spec.Keys, spec.Collection);
            return true;
        }
    }
}
