// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

using System.Security.Cryptography;

using Domovoy.Connectivity.EspHomeApi;
using Domovoy.Connectivity.EspHomeApi.Messages;
using Domovoy.Connectivity.Services;
using Domovoy.Contracts.Capabilities;
using Domovoy.Contracts.Devices;
using Domovoy.Contracts.EspHome;
using Domovoy.Contracts.Messaging;

using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Containers;

using Google.Protobuf;

using Microsoft.Extensions.Logging.Abstractions;

using Xunit;

namespace Domovoy.IntegrationTests;

/// <summary>
/// Opt-in: runs only with <c>DOMOVOY_ESPHOME_HOST_TESTS=1</c>. Needs Docker; pulls the pinned ESPHome image and
/// compiles two boards for the <c>host</c> platform (about two minutes the first time; the toolchain is cached in the
/// volume <c>domovoy-test-esphome-cache</c>).
/// </summary>
public sealed class EspHomeHostFactAttribute : FactAttribute
{
    public EspHomeHostFactAttribute()
    {
        if (!EspHomeHostBoards.Enabled)
            Skip = "Set DOMOVOY_ESPHOME_HOST_TESTS=1 to run against real ESPHome boards (Docker, ~2 min).";
    }
}

/// <summary>Two real ESPHome firmwares in containers: one with a YAML key, one waiting to be given a key.</summary>
public sealed class EspHomeHostBoards : IAsyncLifetime
{
    /// <summary>Keep equal to the Device Builder pin in docker-compose.yml.</summary>
    public const string Image = "ghcr.io/esphome/esphome:2026.11.3";

    public static bool Enabled => Environment.GetEnvironmentVariable("DOMOVOY_ESPHOME_HOST_TESTS") == "1";

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "domovoy-esphome-host-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly List<IContainer> _containers = [];

    public byte[] YamlKey { get; } = RandomNumberGenerator.GetBytes(32);
    public (string Host, int Port) Keyed { get; private set; }
    public (string Host, int Port) Keyless { get; private set; }

    public async Task InitializeAsync()
    {
        if (!Enabled) return;
        Directory.CreateDirectory(_dir);
        await File.WriteAllTextAsync(Path.Combine(_dir, "t-keyed.yaml"),
            Config("t-keyed", "06:35:69:ab:f7:01", $"  encryption:\n    key: \"{Convert.ToBase64String(YamlKey)}\"\n"));
        await File.WriteAllTextAsync(Path.Combine(_dir, "t-keyless.yaml"),
            Config("t-keyless", "06:35:69:ab:f7:02", "  encryption: {}\n"));

        var compile = new ContainerBuilder()
            .WithImage(Image)
            .WithBindMount(_dir, "/config")
            .WithVolumeMount("domovoy-test-esphome-cache", "/cache")
            .WithCommand("compile", "/config/t-keyed.yaml", "/config/t-keyless.yaml")
            .Build();
        _containers.Add(compile);
        await compile.StartAsync();
        var exitCode = await compile.GetExitCodeAsync();
        if (exitCode != 0)
        {
            var (stdout, stderr) = await compile.GetLogsAsync();
            throw new InvalidOperationException($"ESPHome compile failed ({exitCode}):\n{stdout[^Math.Min(3000, stdout.Length)..]}\n{stderr}");
        }

        Keyed = await RunBoardAsync("t-keyed");
        Keyless = await RunBoardAsync("t-keyless");
    }

    private async Task<(string, int)> RunBoardAsync(string name)
    {
        var board = new ContainerBuilder()
            .WithImage(Image)
            .WithBindMount(_dir, "/config")
            .WithEntrypoint($"/config/.esphome/build/{name}/.pioenvs/{name}/program")
            .WithPortBinding(6053, assignRandomHostPort: true)
            .WithWaitStrategy(Wait.ForUnixContainer().UntilMessageIsLogged("Max connections"))
            .Build();
        _containers.Add(board);
        await board.StartAsync();
        return (board.Hostname, board.GetMappedPublicPort(6053));
    }

    private static string Config(string name, string mac, string encryption) => $"""
        esphome:
          name: {name}
          friendly_name: Test {name}
        host:
          mac_address: "{mac}"
        logger:
          level: DEBUG
        api:
        {encryption}  reboot_timeout: 0s
        switch:
          - platform: template
            name: "Relay"
            id: relay
            optimistic: true
        binary_sensor:
          - platform: template
            name: "Door"
            lambda: return id(relay).state;
        sensor:
          - platform: template
            name: "Room Temperature"
            device_class: temperature
            unit_of_measurement: "°C"
            lambda: return 21.5;
            update_interval: 5s
        """;

    public async Task DisposeAsync()
    {
        foreach (var container in _containers) await container.DisposeAsync();
        try { if (Directory.Exists(_dir)) Directory.Delete(_dir, recursive: true); }
        catch (IOException) { /* files the container wrote may linger on some hosts */ }
        catch (UnauthorizedAccessException) { }
    }
}

/// <summary>The P1 protocol layer against real ESPHome firmware (2026.11.3, <c>host</c> platform).</summary>
public sealed class EspHomeHostBoardTests(EspHomeHostBoards boards) : IClassFixture<EspHomeHostBoards>
{
    private static readonly EspHomeApiOptions Options = new() { ClientInfo = "Domovoy host-board tests" };

    private static Task<EspHomeApiConnection> Connect((string Host, int Port) board, byte[] key) =>
        EspHomeApiConnection.ConnectAsync(board.Host, board.Port, _ => key, false, Options, NullLogger.Instance,
            CancellationToken.None);

    [EspHomeHostFact]
    public async Task KeyedBoard_FullSession()
    {
        await using var connection = await Connect(boards.Keyed, boards.YamlKey);
        Assert.Equal("t-keyed", connection.ServerHello.Name);
        Assert.Equal("063569abf701", connection.ServerHello.Mac);

        var info = await connection.GetDeviceInfoAsync();
        Assert.Equal("2026.11.3", info.EsphomeVersion);

        var entities = await connection.ListEntitiesAsync();
        Assert.Equal(3, entities.Count);
        foreach (var entity in entities)
        {
            var name = (string)entity.Descriptor.FindFieldByName("name").Accessor.GetValue(entity);
            var key = (uint)entity.Descriptor.FindFieldByName("key").Accessor.GetValue(entity);
            Assert.True(EspHomeObjectId.MatchesKey(EspHomeObjectId.Compute(name, info.FriendlyName, info.Name, info.MacAddress), key),
                $"object_id of '{name}' does not reproduce its key");
        }

        var relayKey = (uint)entities.OfType<ListEntitiesSwitchResponse>().Single().Key;
        var doorKey = entities.OfType<ListEntitiesBinarySensorResponse>().Single().Key;
        await connection.SubscribeStatesAsync();
        await connection.SendAsync(new SwitchCommandRequest { Key = relayKey, State = true });

        bool relayOn = false, doorOpen = false;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (!(relayOn && doorOpen))
        {
            switch (await connection.Messages.ReadAsync(timeout.Token))
            {
                case SwitchStateResponse s when s.Key == relayKey: relayOn = s.State; break;
                case BinarySensorStateResponse b when b.Key == doorKey: doorOpen = b.State; break;
            }
        }

        await connection.CloseAsync();
        Assert.Equal(EspHomeApiCloseReason.Normal, await connection.Completion);
    }

    [EspHomeHostFact]
    public async Task WrongKey_IsRejected()
    {
        var error = await Assert.ThrowsAsync<EspHomeApiException>(() => Connect(boards.Keyed, RandomNumberGenerator.GetBytes(32)));
        Assert.Equal(EspHomeApiCloseReason.KeyRejected, error.Reason);
    }

    [EspHomeHostFact]
    public async Task YamlKey_CannotBeReplaced()
    {
        await using var connection = await Connect(boards.Keyed, boards.YamlKey);
        Assert.False(await connection.SetEncryptionKeyAsync(RandomNumberGenerator.GetBytes(32)));
    }

    [EspHomeHostFact]
    public async Task KeylessBoard_IsProvisioned()
    {
        var newKey = RandomNumberGenerator.GetBytes(32);
        await using (var zero = await Connect(boards.Keyless, new byte[32]))
        {
            Assert.True(await zero.SetEncryptionKeyAsync(newKey));
            Assert.Equal(EspHomeApiCloseReason.DeviceDisconnected, await zero.Completion.WaitAsync(TimeSpan.FromSeconds(5)));
        }

        await using (var keyed = await Connect(boards.Keyless, newKey))
            Assert.Equal("t-keyless", (await keyed.GetDeviceInfoAsync()).Name);

        var error = await Assert.ThrowsAsync<EspHomeApiException>(() => Connect(boards.Keyless, new byte[32]));
        Assert.Equal(EspHomeApiCloseReason.KeyRejected, error.Reason);
    }

    // Ш3 П3: the adapter serves the real board — the owner entered its YAML key; the entities come from the real
    // ListEntities (object ids empty, computed), a command reaches the board and its state comes back.
    [EspHomeHostFact]
    public async Task Adapter_ServesTheKeyedBoard()
    {
        var store = new FakeBoards();
        var bus = new ApiTestBus();
        var arbiter = new EspHomeChannelArbiter();
        var adapter = new EspHomeApiAdapter(store, bus, arbiter,
            new FirmwareInventoryPublisher(bus, NullLogger<FirmwareInventoryPublisher>.Instance),
            Microsoft.Extensions.Options.Options.Create(new EspHomeApiAdapterOptions()), NullLogger<EspHomeApiAdapter>.Instance);
        const string mac = "063569abf701";
        store.Put(new ApiBoardRecord(mac, "t-keyed", null, null, null, boards.Keyed.Host, boards.Keyed.Port, ["manual"],
            EspHomeApiEncryption.KeySet, Adopted: true, HasKey: false, KeySource: null, HasPendingKey: false, State: "found"));
        store.SetKey(mac, Convert.ToBase64String(boards.YamlKey), EspHomeApiKeySources.Entered);
        var deviceId = DeviceIdFactory.Derive("EspHome", mac);

        try
        {
            await adapter.ReconcileAsync(null, true, CancellationToken.None);
            await Until(() => store.StateOf(mac) == EspHomeApiBoardStates.Connected);

            var device = Assert.Single(bus.Of<DeviceDiscoveredV1>()).Device;
            Assert.Equal(deviceId, device.Id);
            Assert.Equal("Test t-keyed", device.Name);
            Assert.Equal(["door", CapabilityIds.OnOff, CapabilityIds.Temperature], device.Capabilities.Select(c => c.Id).Order());
            await Until(() => bus.Of<DeviceStateReportV1>().Any(s => s.State.ContainsKey(CapabilityIds.Temperature)));

            await adapter.SessionOf(mac)!.CommandAsync(
                new DeviceCommandV1(deviceId, new Dictionary<string, object?> { [CapabilityIds.OnOff] = true }), CancellationToken.None);
            await Until(() => bus.Of<DeviceStateReportV1>().Any(s => s.State.TryGetValue("door", out var v) && v is true));
        }
        finally
        {
            await adapter.StopAsync(CancellationToken.None);
        }
        Assert.False(bus.Of<DeviceOnlineChangedV1>().Last().IsOnline);
    }

    private static async Task Until(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < deadline, "timed out");
            await Task.Delay(50);
        }
    }
}
