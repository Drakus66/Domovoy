// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

using Domovoy.Connectivity.EspHomeApi.Messages;
using Domovoy.Contracts.Ble;

using Prometheus;

namespace Domovoy.Connectivity.EspHomeApi;

/// <summary>
/// One proxy's BLE advertisements folded into a window (Epic 4Q, Ш3 §9): per BLE address the latest advertisement,
/// the strongest signal and how many were heard. A window holds at most <see cref="Cap"/> addresses — a crowded
/// street must not turn into a flood on the bus; what does not fit is counted as dropped. Thread-safe: the
/// connection's reader adds, a timer takes the window.
/// </summary>
internal sealed class EspHomeBleWindow(int cap = EspHomeBleWindow.DefaultCap)
{
    public const int DefaultCap = 500;

    private sealed class Heard
    {
        public uint AddressType;
        public int Rssi;
        public int Count;
        public byte[] Data = [];
    }

    private readonly Lock _gate = new();
    private Dictionary<ulong, Heard> _items = new();
    private int _heard;
    private int _dropped;

    public int Cap { get; } = Math.Max(1, cap);

    /// <summary>Advertisements as the proxy batched them.</summary>
    public void Add(IEnumerable<BluetoothLERawAdvertisement> advertisements)
    {
        lock (_gate)
        {
            foreach (var ad in advertisements)
            {
                _heard++;
                if (!_items.TryGetValue(ad.Address, out var item))
                {
                    if (_items.Count >= Cap)
                    {
                        _dropped++;
                        continue;
                    }
                    item = new Heard { Rssi = ad.Rssi };
                    _items[ad.Address] = item;
                }
                item.AddressType = ad.AddressType;
                item.Rssi = Math.Max(item.Rssi, ad.Rssi);
                item.Count++;
                item.Data = ad.Data.ToByteArray();
            }
        }
    }

    /// <summary>Take the window and start a new one: the addresses, all heard, and how many did not fit.</summary>
    public (IReadOnlyList<BleAdvertisementV1> Items, int Heard, int Dropped) Take()
    {
        Dictionary<ulong, Heard> items;
        int heard, dropped;
        lock (_gate)
        {
            (items, _items) = (_items, new Dictionary<ulong, Heard>());
            (heard, _heard) = (_heard, 0);
            (dropped, _dropped) = (_dropped, 0);
        }
        var list = items
            .Select(kv => new BleAdvertisementV1(
                FormatAddress(kv.Key), (int)kv.Value.AddressType, kv.Value.Rssi, kv.Value.Count, Convert.ToBase64String(kv.Value.Data)))
            .ToList();
        return (list, heard, dropped);
    }

    /// <summary>The 48-bit address as the proxy sends it (a number) → <c>AA:BB:CC:DD:EE:FF</c>.</summary>
    internal static string FormatAddress(ulong address) =>
        string.Join(':', Enumerable.Range(0, 6).Select(i => ((byte)(address >> (8 * (5 - i)))).ToString("X2")));
}

/// <summary>Prometheus counters of the BLE proxies, per proxy board (its MAC).</summary>
internal static class EspHomeBleMetrics
{
    public static readonly Counter Heard = Metrics.CreateCounter(
        "domovoy_esphome_ble_advertisements_total", "BLE advertisements passed on by ESPHome proxies.",
        new CounterConfiguration { LabelNames = ["proxy"] });

    public static readonly Counter Dropped = Metrics.CreateCounter(
        "domovoy_esphome_ble_advertisements_dropped_total", "BLE advertisements not reported: the window was full.",
        new CounterConfiguration { LabelNames = ["proxy"] });
}
