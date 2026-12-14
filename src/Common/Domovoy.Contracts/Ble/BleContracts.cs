// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

namespace Domovoy.Contracts.Ble;

// Bluetooth LE advertisements heard by the house's proxies (Epic 4Q, step Ш3 П7): ESPHome boards with
// `bluetooth_proxy:` pass on what they hear, Connectivity folds it into short windows and puts the windows on the bus.
// Raw on purpose: decoding (BTHome, iBeacon, vendor formats) and room presence belong to consumers, not the core.

/// <summary>
/// What one proxy heard in one window (message type <c>domovoy.ble.advertisements.reported.v1</c>): every BLE address
/// once, with its strongest signal and its latest advertisement.
/// </summary>
/// <param name="ProxyMac">The proxy board's MAC: 12 hex digits, lower case (the house's board id).</param>
/// <param name="ProxyDeviceId">The proxy board's Domovoy device.</param>
/// <param name="WindowUtc">When the window closed.</param>
/// <param name="WindowMs">How long the window was.</param>
/// <param name="Items">One entry per BLE address.</param>
/// <param name="Dropped">Advertisements not reported because the window was full (new addresses past the cap).</param>
public sealed record BleAdvertisementsReportedV1(
    string ProxyMac,
    Guid ProxyDeviceId,
    DateTime WindowUtc,
    int WindowMs,
    IReadOnlyList<BleAdvertisementV1> Items,
    int Dropped = 0);

/// <summary>One BLE address as heard in a window.</summary>
/// <param name="Address">BLE address, <c>AA:BB:CC:DD:EE:FF</c>.</param>
/// <param name="AddressType">As the controller reports it: 0 public, 1 random (others — as given).</param>
/// <param name="Rssi">Strongest signal in the window, dBm.</param>
/// <param name="Count">Advertisements heard in the window.</param>
/// <param name="Data">The latest advertisement (and scan response, as the proxy joined them), base64.</param>
public sealed record BleAdvertisementV1(string Address, int AddressType, int Rssi, int Count, string Data);
