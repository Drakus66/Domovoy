// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

using System.Text.Json;

using Domovoy.Contracts.Scenes;
using Domovoy.DbGateway.Endpoints;
using Domovoy.DbGateway.Models;
using Domovoy.DbGateway.Serializers;

using MongoDB.Bson;
using MongoDB.Driver;

using Xunit;

namespace Domovoy.IntegrationTests;

/// <summary>
/// The globally registered <c>Dictionary&lt;string, object&gt;</c> serializer (scene/rule <c>Set</c>, dashboard
/// <c>Params</c>, device <c>State</c>) against a real Mongo: arrays, nested objects, numbers, strings and null —
/// from CLR values and from HTTP <see cref="JsonElement"/>s — must store as plain BSON and read back, and one
/// such value must never make the whole collection unreadable (it used to: GET /api/automations → 500).
/// </summary>
[Collection("infra")]
[Trait("Category", "Infra")]
public sealed class PlainBsonSerializationTests
{
    private readonly InfraFixture _fx;
    public PlainBsonSerializationTests(InfraFixture fx) => _fx = fx;

    private static JsonElement Json(string json) => JsonDocument.Parse(json).RootElement.Clone();

    [Fact]
    public async Task SceneSet_WithArraysObjectsAndJson_StoresPlainAndReadsBack()
    {
        var scenes = _fx.Db.GetCollection<Scene>(SceneEndpoints.Collection);
        var id = Guid.NewGuid().ToString();
        var scene = new Scene
        {
            Id = id,
            Name = "mixed",
            Targets =
            {
                new SceneTarget
                {
                    DeviceId = "lamp",
                    Set = new()
                    {
                        ["on_off"] = true,
                        ["brightness"] = 40,
                        ["label"] = "warm",
                        ["nothing"] = null,
                        ["color"] = new Dictionary<string, object?> { ["x"] = 0.3, ["y"] = 0.4 },
                        ["effects"] = new List<object?> { "blink", 2 },
                        ["json_array"] = Json("[1, \"a\", {\"k\": true}]"),
                        ["json_object"] = Json("{\"h\": 120, \"s\": [1, 2]}"),
                    },
                },
            },
        };
        await scenes.InsertOneAsync(scene);

        // Stored as plain BSON: a document and an array, no {_t, _v} wrappers.
        var raw = await _fx.Db.GetCollection<BsonDocument>(SceneEndpoints.Collection)
            .Find(new BsonDocument("_id", id)).FirstAsync();
        var set = raw["Targets"][0]["Set"].AsBsonDocument;
        Assert.Equal(new BsonDocument { { "x", 0.3 }, { "y", 0.4 } }, set["color"]);
        Assert.Equal(new BsonArray { "blink", 2.0 }, set["effects"]);
        Assert.Equal(BsonType.Array, set["json_array"].BsonType);
        Assert.Equal(BsonNull.Value, set["nothing"]);

        // And the whole collection still reads.
        var all = await scenes.Find(FilterDefinition<Scene>.Empty).ToListAsync();
        var back = all.Single(s => s.Id == id).Targets[0].Set;
        Assert.Equal(true, back["on_off"]);
        Assert.Equal(40.0, back["brightness"]);
        Assert.Equal("warm", back["label"]);
        Assert.Null(back["nothing"]);
        var color = Assert.IsType<Dictionary<string, object?>>(back["color"]);
        Assert.Equal(0.3, color["x"]);
        Assert.Equal(new object?[] { "blink", 2.0 }, Assert.IsType<List<object?>>(back["effects"]));
        var jsonArray = Assert.IsType<List<object?>>(back["json_array"]);
        Assert.Equal(1.0, jsonArray[0]);
        Assert.Equal(true, Assert.IsType<Dictionary<string, object?>>(jsonArray[2])["k"]);
        var jsonObject = Assert.IsType<Dictionary<string, object?>>(back["json_object"]);
        Assert.Equal(new object?[] { 1.0, 2.0 }, Assert.IsType<List<object?>>(jsonObject["s"]));
    }

    [Fact]
    public async Task LegacyRows_WithArraysAndObjectWrappers_StillRead()
    {
        // What older code could leave behind: a raw array (the old reader threw on it, failing the whole find),
        // an ObjectSerializer {_t, _v} wrapper, a document, ints and longs.
        var collectionName = "plain-bson-" + Guid.NewGuid().ToString("N");
        var raw = _fx.Db.GetCollection<BsonDocument>(collectionName);
        await raw.InsertOneAsync(new BsonDocument
        {
            { "_id", "dash" },
            { "Params", new BsonDocument
            {
                { "list", new BsonArray { 1, "two" } },
                { "wrapped", new BsonDocument { { "_t", "System.Collections.Generic.List`1[System.Object]" }, { "_v", new BsonArray { 3 } } } },
                { "doc", new BsonDocument("a", 1L) },
                { "int", 24 },
                { "when", new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc) },
            } },
        });

        var typed = _fx.Db.GetCollection<ParamsHolder>(collectionName);
        var row = Assert.Single(await typed.Find(FilterDefinition<ParamsHolder>.Empty).ToListAsync());

        Assert.Equal(new object?[] { 1, "two" }, Assert.IsType<List<object?>>(row.Params!["list"]));
        Assert.Equal(new object?[] { 3 }, Assert.IsType<List<object?>>(row.Params["wrapped"]));
        Assert.Equal(1L, Assert.IsType<Dictionary<string, object?>>(row.Params["doc"])["a"]);
        Assert.Equal(24, row.Params["int"]);
        Assert.Equal(new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc), row.Params["when"]);

        await _fx.Db.DropCollectionAsync(collectionName);
    }

    [Fact]
    public void JsonElementSerializer_RoundTripsArraysAndObjects()
    {
        BsonTestSerializers.EnsureRegistered();
        var doc = new JsonHolder { Value = Json("[1, {\"a\": \"b\"}]") }.ToBsonDocument();

        Assert.Equal(BsonType.Array, doc["Value"].BsonType);
        var back = MongoDB.Bson.Serialization.BsonSerializer.Deserialize<JsonHolder>(doc);
        Assert.Equal("[1,{\"a\":\"b\"}]", back.Value.GetRawText());
    }

    [Fact]
    public void PlainValue_OfEventLog_KeepsMapsAndLists()
    {
        var log = new DeviceEventLog
        {
            CapabilityId = "color",
            OldValue = null,
            NewValue = new Dictionary<string, object?> { ["x"] = 0.1, ["y"] = 0.2 },
        };
        var bson = log.ToBsonDocument();
        Assert.Equal(new BsonDocument { { "x", 0.1 }, { "y", 0.2 } }, bson["NewValue"]);

        var back = MongoDB.Bson.Serialization.BsonSerializer.Deserialize<DeviceEventLog>(bson);
        Assert.Equal(0.2, Assert.IsType<Dictionary<string, object?>>(back.NewValue)["y"]);
        Assert.Null(back.OldValue);
        Assert.Equal(new BsonDocument { { "x", 0.1 } }, PlainBson.ToBson(Json("{\"x\": 0.1}")));
    }

    private sealed class ParamsHolder
    {
        public string Id { get; set; } = string.Empty;
        public Dictionary<string, object>? Params { get; set; }
    }

    private sealed class JsonHolder
    {
        public JsonElement Value { get; set; }
    }
}
