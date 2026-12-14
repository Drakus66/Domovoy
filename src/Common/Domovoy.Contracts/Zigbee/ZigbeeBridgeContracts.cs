// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

using System.Text.Json.Serialization;

namespace Domovoy.Contracts.Zigbee;

// Management of the Zigbee2MQTT bridge itself — not of its devices, which speak the ordinary device contract.
// The API gateway asks for permit-join, rename and remove; the connectivity adapter turns them into Zigbee2MQTT
// bridge requests and reports the bridge's state, info and network events back. Bus v7: these used to be plain
// classes in Domovoy.Common published outside the envelope, with the command kind as a bare number.

/// <summary>What the bridge is asked to do.</summary>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum ZigbeeBridgeCommandKind
{
    /// <summary>Open (or, with zero seconds, close) the network for new devices.</summary>
    PermitJoin,

    /// <summary>Give a device a new friendly name.</summary>
    RenameDevice,

    /// <summary>Remove a device from the network.</summary>
    RemoveDevice,
}

/// <summary>A bridge management request (message type <c>domovoy.zigbee.bridge.command.v1</c>).</summary>
/// <param name="Command">What to do.</param>
/// <param name="PermitJoinSeconds">For <see cref="ZigbeeBridgeCommandKind.PermitJoin"/>: how long, 0–254; 0 closes.</param>
/// <param name="Device">For rename and remove: the device's current friendly name.</param>
/// <param name="NewName">For rename: the new friendly name.</param>
public sealed record ZigbeeBridgeCommandV1(
    ZigbeeBridgeCommandKind Command,
    int PermitJoinSeconds = 0,
    string? Device = null,
    string? NewName = null);

/// <summary>Whether the bridge is online (message type <c>domovoy.zigbee.bridge.state.v1</c>).</summary>
public sealed record ZigbeeBridgeStateV1(bool Online);

/// <summary>What the bridge says about itself (message type <c>domovoy.zigbee.bridge.info.v1</c>).</summary>
public sealed record ZigbeeBridgeInfoV1(
    string Version,
    string CoordinatorType,
    string CoordinatorAddress,
    int Channel,
    int PanId,
    bool PermitJoin,
    int PermitJoinTimeout);

/// <summary>
/// A network event — a device joined, announced itself, was interviewed or left (message type
/// <c>domovoy.zigbee.network.event.v1</c>). <paramref name="EventType"/> is Zigbee2MQTT's own word for it
/// (<c>device_joined</c>, <c>device_interview</c>, …).
/// </summary>
public sealed record ZigbeeNetworkEventV1(string EventType, string FriendlyName, string IeeeAddress);
