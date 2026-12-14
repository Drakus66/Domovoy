// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

using System.Net;

using Domovoy.AutomationService.Blocks;
using Domovoy.AutomationService.Configuration;
using Domovoy.AutomationService.Services;
using Domovoy.AutomationService.Ml;
using Domovoy.Contracts.Blocks;

using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

using Xunit;

namespace Domovoy.IntegrationTests;

/// <summary>
/// Block state across restarts and edits (review 2026-12): blocks do not tick — nor overwrite the saved state —
/// before it was read; a config edit keeps the live state instead of rolling back to a minutes-old snapshot; a
/// failed snapshot write is retried instead of being remembered as saved.
/// </summary>
public sealed class BlockRuntimeStateTests
{
    private static readonly Guid Button = Guid.NewGuid();
    private static readonly DateTime Edited = new(2026, 12, 1, 10, 0, 0, DateTimeKind.Utc);

    private sealed class Rig
    {
        public FakeDbGateway Gateway { get; } = new();
        public AutomationBus Bus { get; } = new();
        public DeviceRegistry Registry { get; } = new();
        public BlockStore Store { get; }
        public BlockRuntime Runtime { get; }
        public ControlBlock Counter { get; } = new()
        {
            Id = "counter-1", Name = "presses", TypeId = "counter", UpdatedAt = Edited,
            Inputs = { ["inc"] = new PortBinding { DeviceId = Button.ToString(), CapabilityId = "on_off" } },
        };

        public Rig()
        {
            var db = Gateway.Client();
            var options = Options.Create(new AutomationOptions());
            var catalog = new BlockCatalog(
                new MlModelService(db, new HomeModeState(), new MlRuntimeState(), options, NullLogger<MlModelService>.Instance),
                new SunCalculator(55.0, 82.9), new TariffContext(new SiteContext()), options);
            Store = new BlockStore(db, NullLogger<BlockStore>.Instance);
            Runtime = new BlockRuntime(Bus, Registry, catalog, Store, new BlockStateStore(db, NullLogger<BlockStateStore>.Instance),
                new ZoneCache(db, NullLogger<ZoneCache>.Instance), new DeviceCommandRouter(Bus, NullLogger<DeviceCommandRouter>.Instance),
                NullLogger<BlockRuntime>.Instance);
            Gateway.OnJson(HttpMethod.Get, "api/blocks", () => new[] { Counter });
            Registry.SetValue(Button, "on_off", false);
        }

        public async Task Press()
        {
            Registry.SetValue(Button, "on_off", true);
            await Runtime.TickOnceAsync(CancellationToken.None);
            Registry.SetValue(Button, "on_off", false);
            await Runtime.TickOnceAsync(CancellationToken.None);
        }

        public object? LastCount() => Bus.States.LastOrDefault(s => s.State.ContainsKey("value"))?.State["value"];
    }

    [Fact]
    public async Task GatewayDownAtStart_NoTick_NoWrite_ThenResumesFromSavedState()
    {
        var rig = new Rig();
        await rig.Store.RefreshAsync(CancellationToken.None);
        rig.Gateway.OnStatus(HttpMethod.Get, "api/block-state", HttpStatusCode.ServiceUnavailable);

        Assert.False(await rig.Runtime.TickOnceAsync(CancellationToken.None));
        await rig.Runtime.PersistStateAsync(CancellationToken.None);
        Assert.Empty(rig.Bus.States);
        Assert.Empty(rig.Gateway.Sent(HttpMethod.Put, "api/block-state"));

        rig.Gateway.OnJson(HttpMethod.Get, "api/block-state", () => new[]
        {
            new BlockStateRecord { Id = "counter-1", StateJson = BlockStateJson.Serialize(new Dictionary<string, object?> { ["count"] = 5.0, ["prev"] = false }) },
        });

        Assert.True(await rig.Runtime.TickOnceAsync(CancellationToken.None));
        Assert.Equal(5.0, rig.LastCount());
        await rig.Press();
        Assert.Equal(6.0, rig.LastCount());
    }

    [Fact]
    public async Task ConfigEdit_CarriesTheLiveState_NotTheSnapshot()
    {
        var rig = new Rig();
        await rig.Store.RefreshAsync(CancellationToken.None);
        rig.Gateway.OnJson(HttpMethod.Get, "api/block-state", () => new[]
        {
            new BlockStateRecord { Id = "counter-1", StateJson = BlockStateJson.Serialize(new Dictionary<string, object?> { ["count"] = 1.0 }) },
        });

        await rig.Press();
        await rig.Press();
        Assert.Equal(3.0, rig.LastCount());

        rig.Counter.UpdatedAt = Edited.AddMinutes(1); // the user renamed the block
        rig.Counter.Name = "button presses";
        await rig.Store.RefreshAsync(CancellationToken.None);
        await rig.Runtime.TickOnceAsync(CancellationToken.None);

        Assert.Equal(3.0, rig.LastCount()); // not the stale snapshot's 1
    }

    [Fact]
    public async Task FailedSnapshotWrite_IsRetried_UnchangedStateIsNot()
    {
        var rig = new Rig();
        await rig.Store.RefreshAsync(CancellationToken.None);
        rig.Gateway.OnJson(HttpMethod.Get, "api/block-state", () => Array.Empty<BlockStateRecord>());
        var puts = 0;
        rig.Gateway.On(HttpMethod.Put, "api/block-state/counter-1",
            _ => new HttpResponseMessage(Interlocked.Increment(ref puts) == 1 ? HttpStatusCode.InternalServerError : HttpStatusCode.NoContent));

        await rig.Runtime.TickOnceAsync(CancellationToken.None);
        await rig.Runtime.PersistStateAsync(CancellationToken.None); // 500 — not remembered as saved
        await rig.Runtime.PersistStateAsync(CancellationToken.None); // retried, lands
        await rig.Runtime.PersistStateAsync(CancellationToken.None); // unchanged — skipped

        Assert.Equal(2, puts);
    }
}
