// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

using Domovoy.Connectivity.EspHomeApi;

using Xunit;

namespace Domovoy.IntegrationTests;

/// <summary>
/// <c>object_id</c> computed like the device's C++ (per UTF-8 byte) and checked against entity keys taken from a real
/// ESPHome 2026.11.3 board (spike P0); plus the reconnect backoff.
/// </summary>
public sealed class EspHomeObjectIdTests
{
    [Theory]
    [InlineData("Door", "door", 1877847629u)]
    [InlineData("Room Temperature", "room_temperature", 158441527u)]
    [InlineData("Relay", "relay", 3551080420u)]
    [InlineData("Ping Button", "ping_button", 1084884624u)]
    [InlineData("Target Level", "target_level", 3656745165u)]
    public void AsciiNames_MatchTheDevice(string name, string objectId, uint key)
    {
        var computed = EspHomeObjectId.Compute(name, "P0 keyed", "p0-keyed", "06:35:69:AB:F6:01");
        Assert.Equal(objectId, computed);
        Assert.True(EspHomeObjectId.MatchesKey(computed, key));
    }

    [Fact]
    public void NonAsciiName_IsSanitizedPerByte_AsInMqttTopics()
    {
        // "Температура": 11 letters, 22 UTF-8 bytes. The device's key (969489594) was hashed at build time per code
        // point — 11 underscores — so it cannot be reproduced here, and must not be required to.
        var computed = EspHomeObjectId.Compute("Температура", "", "board", "");
        Assert.Equal(new string('_', 22), computed);
        Assert.False(EspHomeObjectId.MatchesKey(computed, 969489594u));
        Assert.Equal(969489594u, EspHomeObjectId.Fnv1(new string('_', 11)));
    }

    [Fact]
    public void Symbols_KeepDashesAndUnderscores()
    {
        Assert.Equal("co2_-_kitchen__1_", EspHomeObjectId.Compute("CO2 - Kitchen (1)", "", "b", ""));
    }

    [Theory]
    [InlineData("Living Room Sensor", "board", "aa:bb:cc:dd:ee:ff", "living_room_sensor")] // friendly name wins
    [InlineData("", "board", "aa:bb:cc:dd:ee:ff", "board")]                                 // else the node name
    [InlineData("", "board-ddeeff", "aa:bb:cc:dd:ee:ff", "")]                               // name_add_mac_suffix: empty
    public void NamelessEntity_TakesTheDeviceName(string friendlyName, string nodeName, string mac, string expected) =>
        Assert.Equal(expected, EspHomeObjectId.Compute("", friendlyName, nodeName, mac));

    [Fact]
    public void Backoff_DoublesToTheCap_AndResets()
    {
        var backoff = new EspHomeReconnectBackoff(new FixedRandom(0.5)); // 0.5 → no jitter
        var seconds = Enumerable.Range(0, 9).Select(_ => backoff.Next().TotalSeconds).ToArray();
        Assert.Equal([1, 2, 4, 8, 16, 32, 60, 60, 60], seconds);
        backoff.Reset();
        Assert.Equal(1, backoff.Next().TotalSeconds);
    }

    [Theory]
    [InlineData(0.0, 0.8)]
    [InlineData(0.999999, 1.2)]
    public void Backoff_JitterStaysWithinTwentyPercent(double sample, double factor)
    {
        var delay = new EspHomeReconnectBackoff(new FixedRandom(sample)).Next();
        Assert.Equal(factor, delay.TotalSeconds, precision: 3);
    }

    private sealed class FixedRandom(double value) : Random
    {
        public override double NextDouble() => value;
    }
}
