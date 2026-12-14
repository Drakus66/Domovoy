// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

namespace Domovoy.Contracts.Devices;

/// <summary>
/// Device sources (<see cref="DeviceIdentity.AdapterSource"/>) that belong to the core services. A device id is
/// derived from its source (<see cref="DeviceIdFactory"/>), so a plugin allowed to speak for one of these could
/// speak for a Zigbee or ESPHome device of the house: the supervisor refuses them in a plugin's manifest (plan
/// «учётки плагинов» Ф5). Compared case-insensitively. A new core adapter adds its source here.
/// </summary>
public static class CoreDeviceSources
{
    public static readonly IReadOnlySet<string> All = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "Zigbee2Mqtt",
        Native.NativeProtocol.AdapterSource,
        "EspHome",
        "OpenMQTTGateway",
        "MqttDiscovery",
        "ControlBlock",
        "System",
        "Variable",
    };
}
