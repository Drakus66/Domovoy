// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

namespace Domovoy.Contracts.Firmware;

/// <summary>
/// How a firmware target gets a new image (Epic 4O). Plain strings, open like the permission vocabulary: a
/// later adapter may add its own method without a schema change.
/// </summary>
public static class FirmwareUpdateMethods
{
    /// <summary>Over the air, pushed from the house side (ESPHome OTA, Zigbee OTA through Zigbee2MQTT).</summary>
    public const string Ota = "ota";

    /// <summary>Only by hand — a cable to the board (a Mega or a Nano over USB).</summary>
    public const string Manual = "manual";

    /// <summary>The house does not know how this board is updated (a device seen only through HA discovery).</summary>
    public const string Unknown = "unknown";
}

/// <summary>
/// Stable target ids, one namespace per adapter: the unit of a firmware update is the <i>board</i>, which is
/// not the same as a Domovoy device (a Native hub fronts many devices; an ESPHome board is one).
/// </summary>
public static class FirmwareTargetIds
{
    /// <summary>An ESPHome board, keyed by its MAC as ESPHome reports it (lower-case hex, no separators).</summary>
    public static string EspHome(string mac) => $"esphome:{NormalizeMac(mac)}";

    /// <summary>A Domovoy Native board, keyed by its hub id (or by the device id of a single-device board).</summary>
    public static string Native(string hubId) => $"native:{hubId}";

    /// <summary>
    /// Any other board seen through Home-Assistant MQTT discovery (OpenMQTTGateway, a vendor firmware), keyed by
    /// the first identifier of its discovery device block.
    /// </summary>
    public static string Mqtt(string deviceKey) => $"mqtt:{deviceKey}";

    /// <summary>A Zigbee device, keyed by its IEEE address.</summary>
    public static string Zigbee(string ieee) => $"zigbee:{ieee.ToLowerInvariant()}";

    /// <summary>
    /// The MAC in the one form ESPHome uses for its device identifiers: lower-case hex without separators, so
    /// the id from the discover reply and the one from HA discovery match.
    /// </summary>
    public static string NormalizeMac(string mac) =>
        new string(mac.Where(Uri.IsHexDigit).Select(char.ToLowerInvariant).ToArray());
}

/// <summary>
/// One firmware target as its adapter sees it right now (Epic 4O, phase 1 — read-only inventory). The adapter
/// owns the whole snapshot: every report replaces the previous one for the same <see cref="TargetId"/>.
/// </summary>
public sealed record FirmwareTargetV1
{
    /// <summary>Stable id, see <see cref="FirmwareTargetIds"/>.</summary>
    public required string TargetId { get; init; }

    /// <summary>The adapter that reports the board (<c>EspHome</c>, <c>DomovoyNative</c>, <c>Zigbee2Mqtt</c>).</summary>
    public required string AdapterSource { get; init; }

    /// <summary>Board name as the board itself calls it (ESPHome node name, Native hub id, Zigbee friendly name).</summary>
    public required string Name { get; init; }

    /// <summary>The Domovoy devices this board fronts. Ids of devices not discovered yet may be listed.</summary>
    public IReadOnlyList<Guid> DeviceIds { get; init; } = [];

    /// <summary>Chip family (<c>ESP32</c>, <c>ESP8266</c>, …) when the board says it.</summary>
    public string? ChipFamily { get; init; }

    /// <summary>Board or model (<c>esp32dev</c>, a Zigbee model id).</summary>
    public string? Board { get; init; }

    /// <summary>The installed version — a project version when the board declares one, else the firmware's own.</summary>
    public string? InstalledVersion { get; init; }

    /// <summary>The framework version under <see cref="InstalledVersion"/> (ESPHome release) when they differ.</summary>
    public string? FrameworkVersion { get; init; }

    /// <summary>A newer version the board itself announces (an HA <c>update</c> entity), when it differs.</summary>
    public string? AvailableVersion { get; init; }

    /// <summary>Network address (IP) when the board reports one.</summary>
    public string? Address { get; init; }

    /// <summary>See <see cref="FirmwareUpdateMethods"/>.</summary>
    public string UpdateMethod { get; init; } = FirmwareUpdateMethods.Manual;

    /// <summary>The board sleeps (battery): an update waits until it wakes.</summary>
    public bool Sleepy { get; init; }
}

/// <summary>An adapter reports the current snapshot of one firmware target (bus message, Epic 4O phase 1).</summary>
public sealed record FirmwareInventoryReportedV1(FirmwareTargetV1 Target);
