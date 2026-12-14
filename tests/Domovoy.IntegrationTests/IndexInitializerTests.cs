// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

using Domovoy.DbGateway.Endpoints;
using Domovoy.DbGateway.Services;
using Domovoy.DbGateway.Stores.Mongo;

using Microsoft.Extensions.Logging.Abstractions;

using MongoDB.Bson;
using MongoDB.Driver;

using Xunit;

namespace Domovoy.IntegrationTests;

/// <summary>
/// The one list of indexes (<see cref="IndexInitializer"/>) against a real Mongo, on a database of its own: the
/// time-series collections come first (an index build would otherwise create them as ordinary ones), the new
/// event-log indexes for <c>Meta.Kind</c> and time are accepted on a time-series collection, and <c>ml_tasks</c>
/// is not created behind its seed's back.
/// </summary>
[Collection("infra")]
[Trait("Category", "Infra")]
public sealed class IndexInitializerTests
{
    private readonly InfraFixture _fx;
    public IndexInitializerTests(InfraFixture fx) => _fx = fx;

    [Fact]
    public async Task EnsureAll_MakesTimeSeriesThenEveryIndex_AndLeavesMlTasksAlone()
    {
        var db = _fx.Db.Client.GetDatabase("idx-" + Guid.NewGuid().ToString("N")[..12]);
        try
        {
            Assert.True(await IndexInitializer.EnsureAllAsync(db, NullLogger.Instance, rawRetentionDays: 0));

            var collections = await (await db.ListCollectionsAsync()).ToListAsync();
            var events = collections.Single(c => c["name"] == TimeSeriesInitializer.DeviceEventsCollection);
            Assert.Equal("timeseries", events["type"].AsString);

            var eventKeys = await IndexKeysAsync(db, TimeSeriesInitializer.DeviceEventsCollection);
            Assert.Contains(new BsonDocument { { "Meta.Kind", 1 }, { "Timestamp", -1 } }, eventKeys);
            Assert.Contains(new BsonDocument("Timestamp", -1), eventKeys);

            var ttl = (await (await db.GetCollection<BsonDocument>(MlActivityEndpoints.Collection).Indexes.ListAsync()).ToListAsync())
                .Single(i => i["key"].AsBsonDocument == new BsonDocument("Timestamp", 1));
            Assert.Equal(MlActivityEndpoints.RetentionDays * 86400L, ttl["expireAfterSeconds"].ToInt64());

            Assert.Contains(new BsonDocument("SecretHash", 1), await IndexKeysAsync(db, MongoAssistantTokenStore.Collection));
            Assert.DoesNotContain(collections, c => c["name"] == MlTaskEndpoints.Collection);

            // A write path that creates ml_tasks asks for its unique index.
            await db.GetCollection<BsonDocument>(MlTaskEndpoints.Collection).InsertOneAsync(new BsonDocument("TargetKey", "t"));
            await IndexInitializer.EnsureCollectionAsync(db, MlTaskEndpoints.Collection, NullLogger.Instance);
            var unique = (await (await db.GetCollection<BsonDocument>(MlTaskEndpoints.Collection).Indexes.ListAsync()).ToListAsync())
                .Single(i => i["key"].AsBsonDocument == new BsonDocument("TargetKey", 1));
            Assert.True(unique["unique"].ToBoolean());

            // Idempotent.
            Assert.True(await IndexInitializer.EnsureAllAsync(db, NullLogger.Instance, rawRetentionDays: null));
        }
        finally
        {
            await _fx.Db.Client.DropDatabaseAsync(db.DatabaseNamespace.DatabaseName);
        }
    }

    private static async Task<List<BsonDocument>> IndexKeysAsync(IMongoDatabase db, string collection) =>
        (await (await db.GetCollection<BsonDocument>(collection).Indexes.ListAsync()).ToListAsync())
            .Select(i => i["key"].AsBsonDocument).ToList();
}
