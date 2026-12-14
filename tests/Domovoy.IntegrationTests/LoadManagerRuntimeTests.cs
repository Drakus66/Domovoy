// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

using System.Net;

using Domovoy.AutomationService.Services;
using Domovoy.AutomationService.Services.Notifications;
using Domovoy.Contracts.Blocks;
using Domovoy.Contracts.Home;

using Microsoft.Extensions.Logging.Abstractions;

using Xunit;

using Snapshot = Domovoy.AutomationService.Services.DbGatewayClient;

namespace Domovoy.IntegrationTests;

/// <summary>
/// The load manager at runtime (review 2026-12): a shed takes a while to reach the meter, so within the settle
/// window the next reports must not shed load after load; and what was shed survives a restart (persisted under a
/// reserved block-state key, never written before the saved state was read).
/// </summary>
public sealed class LoadManagerRuntimeTests
{
    private static readonly Guid Mains = Guid.NewGuid();
    private static readonly Guid Heater = Guid.NewGuid();  // priority 1 — shed first
    private static readonly Guid Boiler = Guid.NewGuid();  // priority 2

    private sealed class Rig
    {
        public FakeDbGateway Gateway { get; } = new();
        public AutomationBus Bus { get; } = new();
        public DeviceRegistry Registry { get; } = new();
        public HomeModeState Mode { get; } = new();
        public PowerSourceState PowerSource { get; } = new();
        public DateTime Now { get; set; } = new(2026, 12, 1, 18, 0, 0, DateTimeKind.Utc);
        public LoadManager Manager { get; }

        public Rig()
        {
            var dispatcher = new NotificationDispatcher(
                Array.Empty<INotificationChannel>(), new NotificationRuntimeState(), NullLogger<NotificationDispatcher>.Instance);
            Manager = new LoadManager(Bus, Registry, Mode, PowerSource,
                new NotificationQueue(dispatcher, NullLogger<NotificationQueue>.Instance), Gateway.Client(),
                NullLogger<LoadManager>.Instance, () => Now);

            Manager.Sync(
                new[] { MainsMeter(), Load(Heater, "heater", 1), Load(Boiler, "boiler", 2) },
                new LoadManagementSettings
                {
                    Enabled = true, RestoreMarginWatts = 100, MinDwellSeconds = 0,
                    Budgets = { new PowerBudget { PowerSource = PowerSource.Current, LimitWatts = 3000 } },
                });
        }

        private static Snapshot.DeviceSnapshot MainsMeter() => new()
        {
            Id = Mains.ToString(), Name = "mains",
            Capabilities = { new Snapshot.CapabilitySnapshot { Id = "power" } },
            EnergyProfile = new Snapshot.EnergyProfileSnapshot { Track = true, Role = "mains" },
        };

        private Snapshot.DeviceSnapshot Load(Guid id, string name, int priority) => new()
        {
            Id = id.ToString(), Name = name,
            EnergyProfile = new Snapshot.EnergyProfileSnapshot { MaxPowerW = 1500 },
            LoadShedding = new Snapshot.LoadSheddingProfileSnapshot
            {
                Enabled = true,
                ModeTier = { [Mode.Current] = "sheddable" },
                ModePriority = { [Mode.Current] = priority },
            },
        };

        public Task Meter(double watts) =>
            Manager.HandleStateReport(AutomationBus.Report(Mains, "power", watts), CancellationToken.None);

        public bool SwitchedOff(Guid id) => Bus.Commands.Any(c => c.DeviceId == id && Equals(c.Set["on_off"], false));
        public bool SwitchedOn(Guid id) => Bus.Commands.Any(c => c.DeviceId == id && Equals(c.Set["on_off"], true));
    }

    [Fact]
    public async Task WithinSettleWindow_OldReadingDoesNotShedTheNextLoad()
    {
        var rig = new Rig();
        rig.Gateway.OnJson(HttpMethod.Get, "api/block-state", () => Array.Empty<BlockStateRecord>());

        await rig.Meter(4000);
        Assert.True(rig.SwitchedOff(Heater));
        Assert.False(rig.SwitchedOff(Boiler));

        rig.Now += TimeSpan.FromSeconds(5);
        await rig.Meter(4000); // the meter has not caught up yet
        rig.Now += TimeSpan.FromSeconds(10);
        await rig.Meter(3990);
        Assert.False(rig.SwitchedOff(Boiler));

        rig.Now += LoadManager.SettleWindow; // still over once the shed must have landed — a real overload
        await rig.Meter(4000);
        Assert.True(rig.SwitchedOff(Boiler));
    }

    [Fact]
    public async Task WithinSettleWindow_NoRestore()
    {
        var rig = new Rig();
        await rig.Meter(4000);
        Assert.True(rig.SwitchedOff(Heater));

        rig.Now += TimeSpan.FromSeconds(5);
        await rig.Meter(500);
        Assert.False(rig.SwitchedOn(Heater));

        rig.Now += LoadManager.SettleWindow;
        await rig.Meter(500);
        Assert.True(rig.SwitchedOn(Heater));
    }

    [Fact]
    public async Task ShedState_NotWrittenBeforeLoad_ThenSaved_AndRestoredAfterRestart()
    {
        var rig = new Rig();
        rig.Gateway.OnStatus(HttpMethod.Get, "api/block-state", HttpStatusCode.ServiceUnavailable);
        rig.Gateway.OnStatus(HttpMethod.Put, $"api/block-state/{LoadManager.StateKey}", HttpStatusCode.NoContent);
        using var cts = new CancellationTokenSource();
        await rig.Manager.StartAsync(cts.Token);
        try
        {
            await rig.Meter(4000); // sheds the heater while the gateway is still down
            Assert.True(rig.SwitchedOff(Heater));
            await Task.Delay(300);
            Assert.Empty(rig.Gateway.Sent(HttpMethod.Put, "api/block-state"));

            rig.Gateway.OnJson(HttpMethod.Get, "api/block-state", () => Array.Empty<BlockStateRecord>());
            rig.Now += LoadManager.SettleWindow + TimeSpan.FromSeconds(1);
            await rig.Meter(4000); // sheds the boiler → the state is dirty again → load, then save

            Assert.True(await RuleEngineHarness.Eventually(() => rig.Gateway.Sent(HttpMethod.Put, "api/block-state").Any()));
        }
        finally
        {
            await rig.Manager.StopAsync(CancellationToken.None);
        }

        var saved = rig.Gateway.Sent(HttpMethod.Put, "api/block-state").Last().Body!;
        var record = System.Text.Json.JsonSerializer.Deserialize<BlockStateRecord>(saved,
            new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web))!;
        Assert.Equal(LoadManager.StateKey, record.Id);

        // "Restart": a fresh manager reads the saved state and, once there is headroom, brings the loads back.
        var restarted = new Rig { Now = rig.Now.AddMinutes(10) };
        restarted.Gateway.OnJson(HttpMethod.Get, "api/block-state", () => new[] { record });
        Assert.True(await restarted.Manager.LoadStateAsync(CancellationToken.None));
        Assert.Equal(2, restarted.Manager.Snapshot().Stack.Count);

        await restarted.Meter(500);
        Assert.True(restarted.SwitchedOn(Boiler)); // LIFO: the last shed comes back first
    }
}
