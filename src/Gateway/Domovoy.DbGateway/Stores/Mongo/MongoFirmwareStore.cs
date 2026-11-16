// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

using Domovoy.Contracts.Firmware;

using MongoDB.Bson.Serialization.Attributes;
using MongoDB.Driver;

namespace Domovoy.DbGateway.Stores.Mongo;

/// <summary>MongoDB implementation of <see cref="IFirmwareStore"/> (collection <c>firmware_targets</c>).</summary>
public sealed class MongoFirmwareStore : IFirmwareStore
{
    public const string Collection = "firmware_targets";

    private readonly IMongoDatabase _db;
    private int _indexed;

    public MongoFirmwareStore(IMongoDatabase db) => _db = db;

    /// <summary>Stored shape. Device ids are strings: the lookup by device must not depend on the GUID representation.</summary>
    [BsonIgnoreExtraElements]
    private sealed class TargetDocument
    {
        [BsonId]
        public string Id { get; set; } = string.Empty;
        public string AdapterSource { get; set; } = string.Empty;
        public string Name { get; set; } = string.Empty;
        public List<string> DeviceIds { get; set; } = [];
        public string? ChipFamily { get; set; }
        public string? Board { get; set; }
        public string? InstalledVersion { get; set; }
        public string? FrameworkVersion { get; set; }
        public string? AvailableVersion { get; set; }
        public string? Address { get; set; }
        public string UpdateMethod { get; set; } = FirmwareUpdateMethods.Manual;
        public bool Sleepy { get; set; }
        public DateTime FirstSeenAt { get; set; }
        public DateTime ReportedAt { get; set; }
    }

    private IMongoCollection<TargetDocument> Targets => _db.GetCollection<TargetDocument>(Collection);

    private async Task EnsureIndexAsync(CancellationToken ct)
    {
        if (Interlocked.Exchange(ref _indexed, 1) == 1) return;
        await Targets.Indexes.CreateOneAsync(
            new CreateIndexModel<TargetDocument>(
                Builders<TargetDocument>.IndexKeys.Ascending(x => x.DeviceIds),
                new CreateIndexOptions { Name = "device_ids" }),
            cancellationToken: ct);
    }

    public async Task UpsertAsync(FirmwareTargetV1 target, DateTime reportedAt, CancellationToken ct = default)
    {
        await EnsureIndexAsync(ct);
        var update = Builders<TargetDocument>.Update
            .Set(x => x.AdapterSource, target.AdapterSource)
            .Set(x => x.Name, target.Name)
            .Set(x => x.DeviceIds, target.DeviceIds.Select(d => d.ToString()).ToList())
            .Set(x => x.ChipFamily, target.ChipFamily)
            .Set(x => x.Board, target.Board)
            .Set(x => x.InstalledVersion, target.InstalledVersion)
            .Set(x => x.FrameworkVersion, target.FrameworkVersion)
            .Set(x => x.AvailableVersion, target.AvailableVersion)
            .Set(x => x.Address, target.Address)
            .Set(x => x.UpdateMethod, target.UpdateMethod)
            .Set(x => x.Sleepy, target.Sleepy)
            .Set(x => x.ReportedAt, reportedAt)
            .SetOnInsert(x => x.FirstSeenAt, reportedAt);
        await Targets.UpdateOneAsync(x => x.Id == target.TargetId, update, new UpdateOptions { IsUpsert = true }, ct);
    }

    public async Task<IReadOnlyList<FirmwareTargetEntry>> ListAsync(CancellationToken ct = default)
    {
        var docs = await Targets.Find(FilterDefinition<TargetDocument>.Empty)
            .SortBy(x => x.AdapterSource).ThenBy(x => x.Name).ToListAsync(ct);
        return docs.Select(ToEntry).ToList();
    }

    public async Task<FirmwareTargetEntry?> FindByDeviceAsync(Guid deviceId, CancellationToken ct = default)
    {
        var id = deviceId.ToString();
        var doc = await Targets.Find(Builders<TargetDocument>.Filter.AnyEq(x => x.DeviceIds, id))
            .SortByDescending(x => x.ReportedAt).FirstOrDefaultAsync(ct);
        return doc is null ? null : ToEntry(doc);
    }

    private static FirmwareTargetEntry ToEntry(TargetDocument d) => new(
        new FirmwareTargetV1
        {
            TargetId = d.Id,
            AdapterSource = d.AdapterSource,
            Name = d.Name,
            DeviceIds = d.DeviceIds.Select(Guid.Parse).ToList(),
            ChipFamily = d.ChipFamily,
            Board = d.Board,
            InstalledVersion = d.InstalledVersion,
            FrameworkVersion = d.FrameworkVersion,
            AvailableVersion = d.AvailableVersion,
            Address = d.Address,
            UpdateMethod = d.UpdateMethod,
            Sleepy = d.Sleepy,
        },
        d.FirstSeenAt,
        d.ReportedAt);
}
