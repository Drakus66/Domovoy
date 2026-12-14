// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

using Domovoy.Connectivity.EspHomeApi;
using Domovoy.Connectivity.Services;
using Domovoy.Contracts.EspHome;
using Domovoy.Contracts.Lan;

using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

using Xunit;

namespace Domovoy.IntegrationTests;

/// <summary>Where the native-API boards are (Epic 4Q, Ш3 П5, §7): mDNS and MQTT discover replies into the record.</summary>
public sealed class EspHomeApiSightingTests
{
    private const string Mac = "0635690000aa";

    private static LanServiceSeenV1 Service(Dictionary<string, string>? txt = null, string[]? addresses = null, bool gone = false) =>
        new(LanServiceTypes.EspHome, "kitchen", "kitchen", addresses ?? ["fe80::1", "fd00::50", "192.168.1.50"], 6053,
            txt ?? new Dictionary<string, string>
            {
                ["mac"] = "06:35:69:00:00:AA",
                ["version"] = "2026.11.3",
                ["friendly_name"] = "Kitchen",
                ["api_encryption_supported"] = "Noise_NNpsk0_25519_ChaChaPoly_SHA256",
                ["api_provisioning"] = "zero-psk",
            },
            DateTime.UtcNow, gone);

    [Fact]
    public void FromLan_ReadsTheTxt_AndPicksIPv4()
    {
        var s = EspHomeApiSightingParser.FromLan(Service())!;
        Assert.Equal(Mac, s.Mac);
        Assert.Equal(EspHomeApiFoundBy.Mdns, s.Seen.FoundBy);
        Assert.Equal("kitchen", s.Seen.Name);
        Assert.Equal("Kitchen", s.Seen.FriendlyName);
        Assert.Equal("192.168.1.50", s.Seen.Address);
        Assert.Equal(6053, s.Seen.Port);
        Assert.Equal(EspHomeApiEncryption.ZeroPsk, s.Seen.Encryption);
        Assert.Equal("2026.11.3", s.Seen.EsphomeVersion);

        // Only IPv6: the global one, never link-local.
        Assert.Equal("fd00::50", EspHomeApiSightingParser.FromLan(Service(addresses: ["fe80::1", "fd00::50"]))!.Seen.Address);
    }

    [Fact]
    public void FromLan_IgnoresGoodbyes_OtherServices_AndBoardsWithoutAMac()
    {
        Assert.Null(EspHomeApiSightingParser.FromLan(Service(gone: true)));
        Assert.Null(EspHomeApiSightingParser.FromLan(Service() with { ServiceType = "_http._tcp" }));
        Assert.Null(EspHomeApiSightingParser.FromLan(Service(new Dictionary<string, string> { ["version"] = "2026.11.3" })));
        Assert.Equal(Mac, EspHomeApiSightingParser.MacOf(Service(gone: true)));
    }

    [Theory]
    [InlineData("Noise", null, null, EspHomeApiEncryption.KeySet)]
    [InlineData(null, "Noise", "zero-psk", EspHomeApiEncryption.ZeroPsk)]
    [InlineData(null, "Noise", null, null)] // "supported" alone: not certain — the record keeps what it knows
    [InlineData(null, null, null, EspHomeApiEncryption.None)]
    public void Encryption_FromWhatTheBoardAnnounces(string? encryption, string? supported, string? provisioning, string? expected) =>
        Assert.Equal(expected, EspHomeApiSightingParser.Encryption(encryption, supported, provisioning));

    [Fact]
    public void FromDiscoverReply_OnlyForBoardsWithTheApi()
    {
        const string withApi = """
            {"ip":"192.168.1.50","name":"kitchen","friendly_name":"Kitchen","port":6053,"version":"2026.11.3",
             "mac":"0635690000aa","platform":"ESP32","board":"esp32dev","network":"wifi",
             "api_encryption":"Noise_NNpsk0_25519_ChaChaPoly_SHA256"}
            """;
        var s = EspHomeApiSightingParser.FromDiscoverReply(withApi)!;
        Assert.Equal(Mac, s.Mac);
        Assert.Equal(EspHomeApiFoundBy.Mqtt, s.Seen.FoundBy);
        Assert.Equal("192.168.1.50", s.Seen.Address);
        Assert.Equal(6053, s.Seen.Port);
        Assert.Equal(EspHomeApiEncryption.KeySet, s.Seen.Encryption);

        Assert.Null(EspHomeApiSightingParser.FromDiscoverReply("""{"ip":"192.168.1.50","mac":"0635690000aa","version":"2026.11.3"}"""));
        Assert.Null(EspHomeApiSightingParser.FromDiscoverReply("not json"));
        Assert.Null(EspHomeApiSightingParser.FromDiscoverReply("""{"port":6053}"""));
    }

    [Fact]
    public void Intake_WritesOnce_ThenAfterAWhile_AndWakesOnFirstMoveAndReturn()
    {
        var clock = new ManualClock(new DateTimeOffset(2026, 12, 14, 12, 0, 0, TimeSpan.Zero));
        var intake = new EspHomeApiSightingIntake(clock);
        var seen = EspHomeApiSightingParser.FromLan(Service())!;

        var (write, wake) = intake.Decide(seen);
        Assert.NotNull(write);
        Assert.True(wake); // first time here

        Assert.Equal((null, false), intake.Decide(seen)); // the refresh, nothing new

        clock.Advance(EspHomeApiSightingIntake.RewriteAfter);
        Assert.Equal((seen.Seen, false), intake.Decide(seen)); // "last seen" refreshed, no wake

        var moved = seen with { Seen = seen.Seen with { Address = "192.168.1.77" } };
        Assert.Equal((moved.Seen, true), intake.Decide(moved));

        intake.Left(Mac);
        Assert.Equal((null, true), intake.Decide(moved)); // came back: same record, session woken

        intake.WriteFailed(moved);
        Assert.Equal((moved.Seen, false), intake.Decide(moved));
    }

    [Fact]
    public void Intake_KeepsTheMdnsAddress_OverAnMqttOne()
    {
        var clock = new ManualClock(new DateTimeOffset(2026, 12, 14, 12, 0, 0, TimeSpan.Zero));
        var intake = new EspHomeApiSightingIntake(clock);
        intake.Decide(EspHomeApiSightingParser.FromLan(Service())!);

        var mqtt = new EspHomeApiSighting(Mac, new ApiBoardSighting(EspHomeApiFoundBy.Mqtt, Address: "10.0.0.9", Port: 6053));
        var (write, wake) = intake.Decide(mqtt);
        Assert.Null(write!.Address);
        Assert.Null(write.Port);
        Assert.False(wake);

        clock.Advance(EspHomeApiSightingIntake.MdnsAddressHolds);
        var (later, moved) = intake.Decide(mqtt);
        Assert.Equal("10.0.0.9", later!.Address); // mDNS has gone quiet: MQTT's address stands
        Assert.True(moved);
    }

    [Fact]
    public async Task Adapter_RecordsSightings_FromTheIntake()
    {
        var boards = new FakeBoards();
        var bus = new ApiTestBus();
        var intake = new EspHomeApiSightingIntake();
        var adapter = new EspHomeApiAdapter(boards, bus, new EspHomeChannelArbiter(),
            new FirmwareInventoryPublisher(bus, NullLogger<FirmwareInventoryPublisher>.Instance),
            Options.Create(new EspHomeApiAdapterOptions()), NullLogger<EspHomeApiAdapter>.Instance, sightings: intake);

        using var cts = new CancellationTokenSource();
        var loop = adapter.RecordSightingsAsync(cts.Token);
        var seen = EspHomeApiSightingParser.FromLan(Service())!;
        intake.Offer(seen);
        intake.Offer(seen);
        intake.Offer(null);

        await LanDiscoveryTests.Eventually(() => !boards.Sightings.IsEmpty, "sighting recorded");
        await Task.Delay(100);
        var (mac, sighting) = Assert.Single(boards.Sightings);
        Assert.Equal(Mac, mac);
        Assert.Equal(seen.Seen, sighting);

        await cts.CancelAsync();
        await loop;
    }

    private sealed class ManualClock(DateTimeOffset now) : TimeProvider
    {
        private DateTimeOffset _now = now;
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan by) => _now += by;
    }
}
