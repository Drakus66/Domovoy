// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

namespace Domovoy.Connectivity.Services;

public class ZigbeeBridgeInfo
{
    public bool IsOnline { get; set; }
    public string Version { get; set; } = string.Empty;
    public string CoordinatorType { get; set; } = string.Empty;
    public string CoordinatorAddress { get; set; } = string.Empty;
    public int Channel { get; set; }
    public int PanId { get; set; }
    public bool PermitJoin { get; set; }
    public int PermitJoinTimeout { get; set; }
    public DateTime LastUpdated { get; set; } = DateTime.UtcNow;
}

/// <summary>
/// The last bridge state and info Zigbee2MQTT reported, kept so the adapter can re-publish them on the bus for
/// consumers that joined late (see <c>Zigbee2MqttAdapter.RepublishBridgeStateAsync</c>). The device list and
/// per-device state are not kept here: ApiGateway builds its own from the bus (<c>ZigbeeBridgeStateCache</c>).
/// </summary>
public class ZigbeeBridgeCache
{
    private readonly object _lock = new();
    private ZigbeeBridgeInfo _info = new();

    public ZigbeeBridgeInfo GetBridgeInfo()
    {
        lock (_lock) return _info;
    }

    public void UpdateBridgeState(bool isOnline)
    {
        lock (_lock)
        {
            _info.IsOnline = isOnline;
            _info.LastUpdated = DateTime.UtcNow;
        }
    }

    public void UpdateBridgeInfo(ZigbeeBridgeInfo info)
    {
        lock (_lock)
        {
            info.IsOnline = _info.IsOnline;
            info.LastUpdated = DateTime.UtcNow;
            _info = info;
        }
    }
}
