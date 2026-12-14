// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

using System.Collections.Concurrent;

namespace Domovoy.Connectivity.EspHomeApi;

/// <summary>
/// Which channel speaks for an ESPHome board (Epic 4Q, Ш3 §6). A board may reach the house both over MQTT and over
/// the native API, under the same device id; only one of them may publish its discovery, state and online, and carry
/// its commands — otherwise every change would be reported twice and a command sent twice. The API leads while its
/// connection is up; otherwise MQTT, exactly as before Ш3.
/// <para>When the API lets go, MQTT is asked to take over: it re-publishes what it knows of the board (discovery,
/// last state, availability). If it knows nothing, the API side reports the device offline itself.</para>
/// </summary>
public sealed class EspHomeChannelArbiter
{
    private readonly ConcurrentDictionary<Guid, byte> _apiLeads = new();
    private Func<Guid, Task<bool>>? _mqttTakeOver;

    /// <summary>True while the native API holds the board's connection: the MQTT side stays silent for it.</summary>
    public bool ApiLeads(Guid deviceId) => _apiLeads.ContainsKey(deviceId);

    /// <summary>The MQTT side's way to take a board back; true when it had something to publish.</summary>
    public void RegisterMqttTakeOver(Func<Guid, Task<bool>> takeOver) => _mqttTakeOver = takeOver;

    /// <summary>The API connection to the board is up: from now on the API speaks for it.</summary>
    public void ApiConnected(Guid deviceId) => _apiLeads[deviceId] = 0;

    /// <summary>
    /// The API connection is gone: MQTT leads again. Returns true when MQTT took the board over (published its view);
    /// false — nobody speaks for the board now, and the caller reports it offline.
    /// </summary>
    public async Task<bool> ApiDisconnectedAsync(Guid deviceId)
    {
        if (!_apiLeads.TryRemove(deviceId, out _)) return false;
        return _mqttTakeOver is { } takeOver && await takeOver(deviceId);
    }
}
