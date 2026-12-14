// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

namespace Domovoy.LanDiscovery;

using System.Net.Sockets;
using Domovoy.Contracts.Lan;

/// <summary>
/// The services seen on the network and what was last said about each. Folds per-interface announcements into one
/// service, says something only when that service appeared, changed or left, and repeats the live ones on request.
/// Not thread-safe: the worker feeds it from one loop.
/// </summary>
internal sealed class LanServiceTracker
{
    private sealed class Entry
    {
        public readonly Dictionary<string, LanAnnouncement> ByInterface = new(StringComparer.Ordinal);
        public LanAnnouncement Latest = null!;
        public LanServiceSeenV1? LastSent;
    }

    private readonly Dictionary<(string Type, string Instance), Entry> _services = new();

    /// <summary>Live services right now.</summary>
    public int Count => _services.Count;

    /// <summary>Take one announcement in; returns the message to send, or <c>null</c> when nothing changed.</summary>
    public LanServiceSeenV1? Apply(LanAnnouncement announcement, DateTime nowUtc)
    {
        var type = NormalizeType(announcement.ServiceType);
        if (type.Length == 0 || string.IsNullOrWhiteSpace(announcement.Instance)) return null;
        var key = (type.ToLowerInvariant(), announcement.Instance.ToLowerInvariant());

        if (announcement.Kind == LanAnnouncementKind.Removed)
        {
            if (!_services.TryGetValue(key, out var gone)) return null;
            gone.ByInterface.Remove(announcement.Interface, out var left);
            if (gone.ByInterface.Count > 0)
            {
                // Still there on another interface; only the addresses may have shrunk.
                if (ReferenceEquals(gone.Latest, left)) gone.Latest = gone.ByInterface.Values.First();
                return SendIfChanged(gone, type, nowUtc);
            }

            _services.Remove(key);
            return gone.LastSent is null ? null : gone.LastSent with { SeenUtc = nowUtc, Gone = true };
        }

        if (!_services.TryGetValue(key, out var entry))
        {
            entry = new Entry();
            _services[key] = entry;
        }
        entry.ByInterface[announcement.Interface] = announcement;
        entry.Latest = announcement;
        return SendIfChanged(entry, type, nowUtc);
    }

    /// <summary>Every live service again, stamped <paramref name="nowUtc"/> (the periodic repeat).</summary>
    public IReadOnlyList<LanServiceSeenV1> Refresh(DateTime nowUtc)
    {
        var all = new List<LanServiceSeenV1>(_services.Count);
        foreach (var entry in _services.Values)
        {
            if (entry.LastSent is null) continue;
            entry.LastSent = entry.LastSent with { SeenUtc = nowUtc };
            all.Add(entry.LastSent);
        }
        return all;
    }

    private static LanServiceSeenV1? SendIfChanged(Entry entry, string type, DateTime nowUtc)
    {
        var view = View(entry, type, nowUtc);
        if (entry.LastSent is not null && Same(entry.LastSent, view)) return null;
        entry.LastSent = view;
        return view;
    }

    private static LanServiceSeenV1 View(Entry entry, string type, DateTime nowUtc)
    {
        var latest = entry.Latest;
        // Addresses of the host over every interface it was seen on, IPv4 first: that is what a board is dialled at.
        var addresses = entry.ByInterface.Values
            .SelectMany(a => a.Addresses)
            .Where(a => !a.IsIPv6LinkLocal || entry.ByInterface.Count == 1)
            .Distinct()
            .OrderBy(a => a.AddressFamily == AddressFamily.InterNetwork ? 0 : 1)
            .Select(a => a.ToString())
            .ToList();
        return new LanServiceSeenV1(
            type, latest.Instance, NormalizeHost(latest.HostName), addresses, latest.Port, ParseTxt(latest.Txt), nowUtc);
    }

    /// <summary>TXT strings to a map: the first occurrence of a key wins (RFC 6763 §6.4), a bare key has an empty value.</summary>
    internal static IReadOnlyDictionary<string, string> ParseTxt(IEnumerable<string> txt)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in txt)
        {
            if (string.IsNullOrEmpty(item)) continue;
            var eq = item.IndexOf('=');
            var key = eq < 0 ? item : item[..eq];
            if (key.Length == 0) continue;
            map.TryAdd(key, eq < 0 ? "" : item[(eq + 1)..]);
        }
        return map;
    }

    /// <summary><c>_esphomelib._tcp.local.</c> → <c>_esphomelib._tcp</c>.</summary>
    internal static string NormalizeType(string? type)
    {
        var t = (type ?? "").Trim().TrimEnd('.');
        return t.EndsWith(".local", StringComparison.OrdinalIgnoreCase) ? t[..^".local".Length] : t;
    }

    private static string? NormalizeHost(string? host)
    {
        if (string.IsNullOrWhiteSpace(host)) return null;
        var h = host.Trim().TrimEnd('.');
        return h.EndsWith(".local", StringComparison.OrdinalIgnoreCase) ? h[..^".local".Length] : h;
    }

    private static bool Same(LanServiceSeenV1 a, LanServiceSeenV1 b) =>
        a.Gone == b.Gone
        && a.ServiceType == b.ServiceType
        && a.Instance == b.Instance
        && a.HostName == b.HostName
        && a.Port == b.Port
        && a.Addresses.SequenceEqual(b.Addresses)
        && a.Txt.Count == b.Txt.Count
        && a.Txt.All(kv => b.Txt.TryGetValue(kv.Key, out var v) && v == kv.Value);
}
