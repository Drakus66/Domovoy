// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

using Domovoy.DbGateway.Models;
using Domovoy.DbGateway.Serializers;
using Domovoy.DbGateway.Services;

using MongoDB.Bson;
using MongoDB.Driver;

namespace Domovoy.DbGateway.Stores.Mongo;

/// <summary>
/// MongoDB implementation of <see cref="ITelemetryStore"/> (roadmap Epic 3H seam Ф1). All the storage specifics —
/// time-series collections (<see cref="TimeSeriesInitializer"/>), <c>$dateTrunc</c> rollups, <c>$group</c>
/// accumulators, counter-reset-aware delta (<c>$setWindowFields</c> + <c>$shift</c>) — live here, behind the domain interface. Moving a backend (PostgreSQL,
/// Ф2) means writing a sibling implementation; <see cref="Endpoints.HistoryEndpoints"/> and the rest of the
/// gateway never see a <c>BsonDocument</c> or <c>FilterDefinition</c>.
/// </summary>
public sealed class MongoTelemetryStore : ITelemetryStore
{
    private const int DefaultLimit = 500;
    private const int MaxLimit = 5000;
    private const int MaxBatchItems = 200;
    private const int DefaultMaxPoints = 48;
    private static readonly TimeSpan DefaultWindow = TimeSpan.FromHours(24);
    private const string AggError = "agg must be avg, min, max, sum or delta";

    // Bucket size → MongoDB $dateTrunc unit. Closed allow-list (no injection).
    private static readonly Dictionary<string, string> BucketUnits = new(StringComparer.OrdinalIgnoreCase)
    {
        ["minute"] = "minute", ["hour"] = "hour", ["day"] = "day",
    };

    private readonly IMongoDatabase _db;

    public MongoTelemetryStore(IMongoDatabase db) => _db = db;

    private IMongoCollection<DeviceEventLog> Events =>
        _db.GetCollection<DeviceEventLog>(TimeSeriesInitializer.DeviceEventsCollection);
    private IMongoCollection<SensorReading> Readings =>
        _db.GetCollection<SensorReading>(TimeSeriesInitializer.SensorReadingsCollection);

    public async Task<IReadOnlyList<EventLogRow>> QueryEventsAsync(
        string? deviceId, string? capabilityId, string? zoneId, string? kind,
        DateTime? from, DateTime? to, int? limit, CancellationToken ct)
    {
        var (lo, hi, take) = Window(from, to, limit);
        var b = Builders<DeviceEventLog>.Filter;
        var filters = new List<FilterDefinition<DeviceEventLog>> { b.Gte(x => x.Timestamp, lo), b.Lte(x => x.Timestamp, hi) };
        if (!string.IsNullOrEmpty(deviceId)) filters.Add(b.Eq(x => x.Meta.DeviceId, deviceId));
        if (!string.IsNullOrEmpty(zoneId)) filters.Add(b.Eq(x => x.Meta.ZoneId, zoneId));
        if (!string.IsNullOrEmpty(kind)) filters.Add(b.Eq(x => x.Meta.Kind, kind));
        if (!string.IsNullOrEmpty(capabilityId)) filters.Add(b.Eq(x => x.CapabilityId, capabilityId));

        var docs = await Events.Find(b.And(filters)).SortByDescending(x => x.Timestamp).Limit(take).ToListAsync(ct);
        return docs.Select(d => new EventLogRow(
            d.Timestamp, d.Meta.DeviceId, d.Meta.ZoneId, d.Meta.Kind, d.CapabilityId,
            d.OldValue, d.NewValue, d.TriggerSource, d.TriggerId, d.RuleId, d.DecisionId, d.Mode, d.CorrelationId,
            d.Initiator)).ToList();
    }

    public async Task<IReadOnlyList<TelemetryRow>> QueryTelemetryAsync(
        string? deviceId, string? capabilityId, string? zoneId,
        DateTime? from, DateTime? to, int? limit, CancellationToken ct)
    {
        var (lo, hi, take) = Window(from, to, limit);
        var b = Builders<SensorReading>.Filter;
        var filters = new List<FilterDefinition<SensorReading>> { b.Gte(x => x.Timestamp, lo), b.Lte(x => x.Timestamp, hi) };
        if (!string.IsNullOrEmpty(deviceId)) filters.Add(b.Eq(x => x.Meta.DeviceId, deviceId));
        if (!string.IsNullOrEmpty(zoneId)) filters.Add(b.Eq(x => x.Meta.ZoneId, zoneId));
        if (!string.IsNullOrEmpty(capabilityId)) filters.Add(b.Eq(x => x.Meta.CapabilityId, capabilityId));

        var docs = await Readings.Find(b.And(filters)).SortByDescending(x => x.Timestamp).Limit(take).ToListAsync(ct);
        return docs.Select(d => new TelemetryRow(
            d.Timestamp, d.Meta.DeviceId, d.Meta.ZoneId, d.Meta.CapabilityId, d.Meta.Unit, d.Value)).ToList();
    }

    public Task<long> CountTelemetryAsync(string? capabilityId, string? zoneId, DateTime? from, DateTime? to, CancellationToken ct) =>
        Readings.CountDocumentsAsync(TelemetryFilter(capabilityId, zoneId, from, to), cancellationToken: ct);

    public async Task<IReadOnlyList<ZoneCount>> CountTelemetryByZoneAsync(string? capabilityId, DateTime? from, DateTime? to, CancellationToken ct) =>
        await CountByZone(Readings, TelemetryFilter(capabilityId, null, from, to), ct);

    public Task<long> CountEventsAsync(string? capabilityId, string? zoneId, DateTime? from, DateTime? to, CancellationToken ct) =>
        Events.CountDocumentsAsync(EventFilter(capabilityId, zoneId, from, to), cancellationToken: ct);

    public async Task<IReadOnlyList<ZoneCount>> CountEventsByZoneAsync(string? capabilityId, DateTime? from, DateTime? to, CancellationToken ct) =>
        await CountByZone(Events, EventFilter(capabilityId, null, from, to), ct);

    public async Task<DateTime?> EarliestEventAsync(CancellationToken ct)
    {
        // Deliberately not windowed: the true oldest event over the whole collection (3I cold-start gate).
        var oldest = await Events.Find(FilterDefinition<DeviceEventLog>.Empty)
            .SortBy(x => x.Timestamp).Limit(1).FirstOrDefaultAsync(ct);
        return oldest?.Timestamp;
    }

    public async Task<IReadOnlyList<AggregateBucket>> AggregateTelemetryAsync(
        string? deviceId, string? capabilityId, string? zoneId,
        DateTime? from, DateTime? to, string? bucket, string? agg, CancellationToken ct)
    {
        if (!BucketUnits.TryGetValue(bucket ?? "hour", out var unit))
            throw new ArgumentException("bucket must be minute, hour or day");
        var which = (agg ?? "avg").ToLowerInvariant();
        if (!AggAllowed(which)) throw new ArgumentException(AggError);

        var (lo, hi, _) = Window(from, to, null);
        var match = new BsonDocument { { "Timestamp", new BsonDocument { { "$gte", lo }, { "$lte", hi } } } };
        if (!string.IsNullOrEmpty(deviceId)) match["Meta.DeviceId"] = deviceId;
        if (!string.IsNullOrEmpty(zoneId)) match["Meta.ZoneId"] = zoneId;
        if (!string.IsNullOrEmpty(capabilityId)) match["Meta.CapabilityId"] = capabilityId;

        var stages = new List<BsonDocument> { new("$match", match) };
        if (which == "delta") stages.AddRange(StepStages());
        stages.Add(new BsonDocument("$group", GroupStage(TruncTime(unit), which == "delta")));
        stages.Add(new BsonDocument("$sort", new BsonDocument("_id", 1)));
        stages.Add(new BsonDocument("$limit", MaxLimit));

        var rows = await Readings.Aggregate<BsonDocument>(stages.ToArray(), DiskUse, ct).ToListAsync(ct);
        return rows.Select(r => BucketOf(r, r["_id"].ToUniversalTime(), which)).ToList();
    }

    public async Task<IReadOnlyList<SeriesResult>> AggregateBatchAsync(
        IReadOnlyList<SeriesSpec>? series, DateTime? from, DateTime? to, string? bucket, string? agg, int? maxPoints, CancellationToken ct)
    {
        if (!BucketUnits.TryGetValue(bucket ?? "hour", out var unit))
            throw new ArgumentException("bucket must be minute, hour or day");
        var which = (agg ?? "avg").ToLowerInvariant();
        if (!AggAllowed(which)) throw new ArgumentException(AggError);

        var specs = ValidSpecs(series);
        if (specs.Count > MaxBatchItems) throw new ArgumentException($"at most {MaxBatchItems} series per request");
        if (specs.Count == 0) return new List<SeriesResult>();

        var cap = Math.Clamp(maxPoints ?? DefaultMaxPoints, 1, MaxLimit);
        var (lo, hi, _) = Window(from, to, null);

        var stages = new List<BsonDocument> { new("$match", SeriesMatch(specs, lo, hi)) };
        if (which == "delta") stages.AddRange(StepStages());
        stages.Add(new BsonDocument("$group", GroupStage(new BsonDocument
        {
            { "d", "$Meta.DeviceId" },
            { "c", "$Meta.CapabilityId" },
            { "t", TruncTime(unit) },
        }, which == "delta")));
        // The newest `cap` buckets of EACH series. A single $limit over all series after the sort used to starve
        // the series sorting last (by device id): with a few devices over a month their energy came out short.
        stages.Add(new BsonDocument("$setWindowFields", new BsonDocument
        {
            { "partitionBy", new BsonDocument { { "d", "$_id.d" }, { "c", "$_id.c" } } },
            { "sortBy", new BsonDocument("_id.t", -1) },
            { "output", new BsonDocument("n", new BsonDocument("$documentNumber", new BsonDocument())) },
        }));
        stages.Add(new BsonDocument("$match", new BsonDocument("n", new BsonDocument("$lte", cap))));
        stages.Add(new BsonDocument("$sort", new BsonDocument { { "_id.d", 1 }, { "_id.c", 1 }, { "_id.t", 1 } }));

        var rows = await Readings.Aggregate<BsonDocument>(stages.ToArray(), DiskUse, ct).ToListAsync(ct);

        var byKey = new Dictionary<(string, string), List<AggregateBucket>>();
        foreach (var r in rows)
        {
            var id = r["_id"].AsBsonDocument;
            var key = (id["d"].AsString, id["c"].AsString);
            if (!byKey.TryGetValue(key, out var list)) byKey[key] = list = new List<AggregateBucket>();
            list.Add(BucketOf(r, id["t"].ToUniversalTime(), which));
        }

        return specs.Select(s =>
        {
            var list = byKey.TryGetValue((s.DeviceId, s.CapabilityId), out var l)
                ? (l.Count > cap ? l.GetRange(l.Count - cap, cap) : l)
                : new List<AggregateBucket>();
            return new SeriesResult(s.DeviceId, s.CapabilityId, list);
        }).ToList();
    }

    public async Task<IReadOnlyList<SeriesTotal>> GrowthBySeriesAsync(
        IReadOnlyList<SeriesSpec>? series, DateTime? from, DateTime? to, CancellationToken ct)
    {
        var specs = ValidSpecs(series);
        if (specs.Count == 0) return new List<SeriesTotal>();
        var (lo, hi, _) = Window(from, to, null);

        var stages = new List<BsonDocument> { new("$match", SeriesMatch(specs, lo, hi)) };
        stages.AddRange(StepStages());
        stages.Add(new BsonDocument("$group", new BsonDocument
        {
            { "_id", new BsonDocument { { "d", "$Meta.DeviceId" }, { "c", "$Meta.CapabilityId" } } },
            { "total", new BsonDocument("$sum", "$step") },
        }));

        var rows = await Readings.Aggregate<BsonDocument>(stages.ToArray(), DiskUse, ct).ToListAsync(ct);
        var byKey = rows.ToDictionary(
            r => (r["_id"]["d"].AsString, r["_id"]["c"].AsString), r => r["total"].ToDouble());
        return specs.Select(s => new SeriesTotal(
            s.DeviceId, s.CapabilityId, byKey.TryGetValue((s.DeviceId, s.CapabilityId), out var t) ? t : 0)).ToList();
    }

    public async Task<IReadOnlyList<BucketTotal>> GrowthByBucketAsync(
        IReadOnlyList<SeriesSpec>? series, DateTime? from, DateTime? to, string? bucket, CancellationToken ct)
    {
        if (!BucketUnits.TryGetValue(bucket ?? "hour", out var unit))
            throw new ArgumentException("bucket must be minute, hour or day");
        var specs = ValidSpecs(series);
        if (specs.Count == 0) return new List<BucketTotal>();
        var (lo, hi, _) = Window(from, to, null);

        var stages = new List<BsonDocument> { new("$match", SeriesMatch(specs, lo, hi)) };
        stages.AddRange(StepStages());
        stages.Add(new BsonDocument("$group", new BsonDocument
        {
            { "_id", TruncTime(unit) },
            { "total", new BsonDocument("$sum", "$step") },
        }));
        stages.Add(new BsonDocument("$sort", new BsonDocument("_id", 1)));

        var rows = await Readings.Aggregate<BsonDocument>(stages.ToArray(), DiskUse, ct).ToListAsync(ct);
        return rows.Select(r => new BucketTotal(r["_id"].ToUniversalTime(), r["total"].ToDouble())).ToList();
    }

    public async Task<IReadOnlyList<LatestEventRow>> LatestByDeviceAsync(
        IReadOnlyList<string>? deviceIds, DateTime? from, DateTime? to, CancellationToken ct)
    {
        var ids = (deviceIds ?? Array.Empty<string>()).Where(s => !string.IsNullOrEmpty(s)).Distinct().ToList();
        if (ids.Count > MaxBatchItems) throw new ArgumentException($"at most {MaxBatchItems} devices per request");
        if (ids.Count == 0) return new List<LatestEventRow>();

        var (lo, hi, _) = Window(from, to, null);
        var pipeline = new[]
        {
            new BsonDocument("$match", new BsonDocument
            {
                { "Timestamp", new BsonDocument { { "$gte", lo }, { "$lte", hi } } },
                { "Meta.DeviceId", new BsonDocument("$in", new BsonArray(ids)) },
            }),
            new BsonDocument("$sort", new BsonDocument("Timestamp", -1)),
            new BsonDocument("$group", new BsonDocument
            {
                { "_id", "$Meta.DeviceId" },
                { "Timestamp", new BsonDocument("$first", "$Timestamp") },
                { "CapabilityId", new BsonDocument("$first", "$CapabilityId") },
                { "TriggerSource", new BsonDocument("$first", "$TriggerSource") },
                { "TriggerId", new BsonDocument("$first", "$TriggerId") },
                { "RuleId", new BsonDocument("$first", "$RuleId") },
                { "CorrelationId", new BsonDocument("$first", "$CorrelationId") },
                { "NewValue", new BsonDocument("$first", "$NewValue") },
            }),
        };

        var rows = await Events.Aggregate<BsonDocument>(pipeline, cancellationToken: ct).ToListAsync(ct);
        string? Str(BsonDocument d, string f) => d.TryGetValue(f, out var v) && !v.IsBsonNull ? v.AsString : null;

        return rows.Select(r => new LatestEventRow(
            r["_id"].AsString,
            r["Timestamp"].ToUniversalTime(),
            Str(r, "CapabilityId") ?? string.Empty,
            Str(r, "TriggerSource") ?? string.Empty,
            Str(r, "TriggerId"),
            Str(r, "RuleId"),
            Str(r, "CorrelationId"),
            r.TryGetValue("NewValue", out var nv) ? PlainBson.FromBson(nv) : null)).ToList();
    }

    private static bool AggAllowed(string agg) => agg is "avg" or "min" or "max" or "sum" or "delta";

    private static readonly AggregateOptions DiskUse = new() { AllowDiskUse = true };

    private static BsonDocument TruncTime(string unit) => new("$dateTrunc", new BsonDocument
        { { "date", "$Timestamp" }, { "unit", unit }, { "binSize", 1 } });

    private static List<SeriesSpec> ValidSpecs(IReadOnlyList<SeriesSpec>? series) =>
        (series ?? Array.Empty<SeriesSpec>())
            .Where(s => !string.IsNullOrEmpty(s.DeviceId) && !string.IsNullOrEmpty(s.CapabilityId))
            .Distinct().ToList();

    /// <summary>The window plus the requested series, one <c>$in</c> of devices per capability.</summary>
    private static BsonDocument SeriesMatch(IReadOnlyList<SeriesSpec> specs, DateTime lo, DateTime hi) => new()
    {
        { "Timestamp", new BsonDocument { { "$gte", lo }, { "$lte", hi } } },
        { "$or", new BsonArray(specs.GroupBy(s => s.CapabilityId, StringComparer.Ordinal).Select(g => new BsonDocument
            {
                { "Meta.CapabilityId", g.Key },
                { "Meta.DeviceId", new BsonDocument("$in", new BsonArray(g.Select(s => s.DeviceId).Distinct())) },
            })) },
    };

    /// <summary>
    /// Growth of a cumulative counter per sample: <c>step</c> = this value minus the previous sample of the same
    /// series (device, capability) in the window. A drop means the counter was reset (device reboot), so the step
    /// is the new value itself — read as "restarted from zero and climbed to it". The first sample of a series in
    /// the window has nothing to compare with and adds 0. Summing steps per bucket keeps the growth between
    /// buckets: an hour with a single reading still gets what was used since the reading before it.
    /// </summary>
    private static IEnumerable<BsonDocument> StepStages()
    {
        yield return new BsonDocument("$project", new BsonDocument
            { { "Timestamp", 1 }, { "Meta.DeviceId", 1 }, { "Meta.CapabilityId", 1 }, { "Value", 1 } });
        yield return new BsonDocument("$setWindowFields", new BsonDocument
        {
            { "partitionBy", new BsonDocument { { "d", "$Meta.DeviceId" }, { "c", "$Meta.CapabilityId" } } },
            { "sortBy", new BsonDocument("Timestamp", 1) },
            { "output", new BsonDocument("prev", new BsonDocument("$shift", new BsonDocument
                { { "output", "$Value" }, { "by", -1 }, { "default", BsonNull.Value } })) },
        });
        yield return new BsonDocument("$set", new BsonDocument("step", new BsonDocument("$cond", new BsonArray
        {
            new BsonDocument("$eq", new BsonArray { "$prev", BsonNull.Value }),
            0,
            new BsonDocument("$max", new BsonArray
            {
                0,
                new BsonDocument("$cond", new BsonArray
                {
                    new BsonDocument("$gte", new BsonArray { "$Value", "$prev" }),
                    new BsonDocument("$subtract", new BsonArray { "$Value", "$prev" }),
                    "$Value",
                }),
            }),
        })));
    }

    private static BsonDocument GroupStage(BsonValue id, bool withDelta)
    {
        var group = new BsonDocument
        {
            { "_id", id },
            { "avg", new BsonDocument("$avg", "$Value") },
            { "min", new BsonDocument("$min", "$Value") },
            { "max", new BsonDocument("$max", "$Value") },
            { "sum", new BsonDocument("$sum", "$Value") },
            { "count", new BsonDocument("$sum", 1) },
        };
        if (withDelta) group["delta"] = new BsonDocument("$sum", "$step");
        return group;
    }

    private static AggregateBucket BucketOf(BsonDocument r, DateTime ts, string which)
    {
        var avg = r["avg"].ToDouble();
        var min = r["min"].ToDouble();
        var max = r["max"].ToDouble();
        var sum = r["sum"].ToDouble();
        var value = which switch
        {
            "min" => min, "max" => max, "sum" => sum,
            "delta" => r.TryGetValue("delta", out var d) ? d.ToDouble() : 0,
            _ => avg,
        };
        return new AggregateBucket(ts, value, min, max, avg, r["count"].ToInt64());
    }

    private static FilterDefinition<SensorReading> TelemetryFilter(string? capabilityId, string? zoneId, DateTime? from, DateTime? to)
    {
        var (lo, hi, _) = Window(from, to, null);
        var b = Builders<SensorReading>.Filter;
        var filter = b.Gte(x => x.Timestamp, lo) & b.Lte(x => x.Timestamp, hi);
        if (!string.IsNullOrEmpty(capabilityId)) filter &= b.Eq(x => x.Meta.CapabilityId, capabilityId);
        if (!string.IsNullOrEmpty(zoneId)) filter &= b.Eq(x => x.Meta.ZoneId, zoneId);
        return filter;
    }

    private static FilterDefinition<DeviceEventLog> EventFilter(string? capabilityId, string? zoneId, DateTime? from, DateTime? to)
    {
        var (lo, hi, _) = Window(from, to, null);
        var b = Builders<DeviceEventLog>.Filter;
        var filter = b.Gte(x => x.Timestamp, lo) & b.Lte(x => x.Timestamp, hi);
        if (!string.IsNullOrEmpty(capabilityId)) filter &= b.Eq(x => x.CapabilityId, capabilityId);
        if (!string.IsNullOrEmpty(zoneId)) filter &= b.Eq(x => x.Meta.ZoneId, zoneId);
        return filter;
    }

    private static async Task<List<ZoneCount>> CountByZone<T>(IMongoCollection<T> collection, FilterDefinition<T> filter, CancellationToken ct)
    {
        var rows = await collection.Aggregate()
            .Match(filter)
            .Group(new BsonDocument { { "_id", "$Meta.ZoneId" }, { "count", new BsonDocument("$sum", 1) } })
            .ToListAsync(ct);
        return rows.Select(r => new ZoneCount(r["_id"].IsBsonNull ? "" : r["_id"].AsString, r["count"].ToInt64())).ToList();
    }

    private static (DateTime from, DateTime to, int limit) Window(DateTime? from, DateTime? to, int? limit)
    {
        var hi = to?.ToUniversalTime() ?? DateTime.UtcNow;
        var lo = from?.ToUniversalTime() ?? hi - DefaultWindow;
        var take = Math.Clamp(limit ?? DefaultLimit, 1, MaxLimit);
        return (lo, hi, take);
    }
}
