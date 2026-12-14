// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

using Domovoy.Contracts.Devices;
using Domovoy.DbGateway.Endpoints;
using Domovoy.DbGateway.Models;
using Domovoy.DbGateway.Services;
using Domovoy.Narrative;

using Microsoft.Extensions.Logging.Abstractions;

using MongoDB.Bson;
using MongoDB.Driver;

using Xunit;

namespace Domovoy.IntegrationTests;

/// <summary>
/// The diary's baseline counts (<see cref="DiaryMiner.PatternCountsAsync"/>) are now grouped by the database
/// instead of loading every event of a month; they must equal what counting the mined beats one by one gives.
/// The events sit in a window of their own (2001), away from what other tests write.
/// </summary>
[Collection("infra")]
[Trait("Category", "Infra")]
public sealed class DiaryBaselineTests
{
    private readonly InfraFixture _fx;
    public DiaryBaselineTests(InfraFixture fx) => _fx = fx;

    [Fact]
    public async Task PatternCounts_EqualCountingTheMinedBeats()
    {
        var from = new DateTime(2001, 3, 1, 0, 0, 0, DateTimeKind.Utc).AddMinutes(Random.Shared.Next(0, 100_000));
        var lamp = Guid.NewGuid().ToString();
        var thermostat = Guid.NewGuid().ToString();
        var unknown = Guid.NewGuid().ToString();

        await _fx.Db.GetCollection<CapabilityDeviceDocument>(CapabilityDeviceEndpoints.Collection).InsertManyAsync(new[]
        {
            new CapabilityDeviceDocument { Id = lamp, Name = "lamp", AutoArchetype = DeviceArchetypes.Light },
            new CapabilityDeviceDocument
            {
                Id = thermostat, Name = "thermostat", AutoArchetype = DeviceArchetypes.Sensor, Archetype = DeviceArchetypes.Thermostat,
            },
        });

        var i = 0;
        DeviceEventLog Ev(string device, string cap, object? oldValue, object? newValue) => new()
        {
            Timestamp = from.AddMinutes(++i),
            Meta = new EventMeta { DeviceId = device, ZoneId = "z", Kind = EventKinds.StateChange },
            CapabilityId = cap, OldValue = oldValue, NewValue = newValue, TriggerSource = TriggerSources.Device,
        };

        await _fx.Db.GetCollection<DeviceEventLog>(TimeSeriesInitializer.DeviceEventsCollection).InsertManyAsync(new[]
        {
            Ev(lamp, "on_off", false, true), Ev(lamp, "on_off", true, false), Ev(lamp, "on_off", false, true),
            Ev(lamp, "brightness", 10.0, 40.0), Ev(lamp, "brightness", 40, 20), Ev(lamp, "brightness", 20.0, 20.5),
            Ev(lamp, "brightness", null, 30.0),
            Ev(thermostat, "target_temperature", 20.0, 21.0), Ev(thermostat, "hvac_mode", "heat", "off"),
            Ev(thermostat, "hvac_mode", "off", "on"),
            Ev(unknown, "contact", "closed", "open"), Ev(unknown, "label", "a", "b"),
        });

        var miner = new DiaryMiner(_fx.Db);
        var to = from.AddDays(1);
        var expected = (await miner.MineAsync(from, to))
            .GroupBy(b => $"{b.ArchetypeKey}.{b.CapabilityId}.{b.Transition}", StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.Count(), StringComparer.OrdinalIgnoreCase);

        var counts = await miner.PatternCountsAsync(from, to);

        Assert.Equal(12, expected.Values.Sum());
        Assert.Equal(expected.OrderBy(kv => kv.Key), counts.OrderBy(kv => kv.Key));
        Assert.Equal(2, counts[$"{DeviceArchetypes.Light}.brightness.Increase"]); // 10→40, 20→20.5
    }

    [Fact]
    public async Task BuildPending_RemembersQuietDays_SoTheyAreNotMinedAgain()
    {
        var builder = new HouseDiaryBuilder(
            _fx.Db, new DiaryMiner(_fx.Db),
            new LanguagePackProvider(_fx.Db, NullLogger<LanguagePackProvider>.Instance),
            new NarrativeRendererSelector(new INarrativeRenderer[] { new RuLanguagePackRenderer() }),
            NullLogger<HouseDiaryBuilder>.Instance);

        await builder.BuildPendingAsync(default);

        // Every day of the lookback is now either narrated or marked quiet — the next hourly cycle has nothing
        // to mine and skips the month-long baseline altogether.
        // Days 2..6 back are inside the lookback whatever the site's time zone (another test may have set one).
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        var ids = Enumerable.Range(2, 5).Select(o => $"story-{today.AddDays(-o):yyyy-MM-dd}").ToList();
        var built = await _fx.Db.GetCollection<BsonDocument>(HomeStoryEndpoints.Collection)
            .Find(Builders<BsonDocument>.Filter.In("_id", ids)).ToListAsync();
        var quiet = await _fx.Db.GetCollection<BsonDocument>(HouseDiaryBuilder.QuietDaysCollection)
            .Find(Builders<BsonDocument>.Filter.In("_id", ids)).ToListAsync();

        Assert.Equal(ids.OrderBy(x => x), built.Concat(quiet).Select(d => d["_id"].AsString).OrderBy(x => x));
    }
}
