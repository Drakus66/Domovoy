// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using System.Threading.Channels;

using Domovoy.Contracts.EspHome;
using Domovoy.Contracts.Firmware;
using Domovoy.Contracts.Lan;

namespace Domovoy.Connectivity.EspHomeApi;

/// <summary>A board seen somewhere on the network: its MAC and what was learned (Ш3 §7).</summary>
public sealed record EspHomeApiSighting(string Mac, ApiBoardSighting Seen);

/// <summary>
/// Reading where a board is from what it announces (Epic 4Q, Ш3 §7): the mDNS service <c>_esphomelib._tcp</c> that
/// lan-discovery reports, and the board's reply on <c>esphome/discover</c> that the MQTT adapter already hears. The
/// keys are ESPHome's own (2026.11: <c>components/mdns/mdns_component.cpp</c>, <c>components/mqtt/mqtt_client.cpp</c>).
/// </summary>
internal static class EspHomeApiSightingParser
{
    /// <summary>A live ESPHome service with a MAC → a sighting; anything else (a goodbye too) → null.</summary>
    public static EspHomeApiSighting? FromLan(LanServiceSeenV1 service)
    {
        if (service.Gone || !IsEspHome(service)) return null;
        if (MacOf(service) is not { } mac) return null;

        string? Txt(string key) =>
            service.Txt.TryGetValue(key, out var v) && !string.IsNullOrWhiteSpace(v) ? v : null;

        return new EspHomeApiSighting(mac, new ApiBoardSighting(
            EspHomeApiFoundBy.Mdns,
            Name: NullIfBlank(service.Instance),
            FriendlyName: Txt("friendly_name"),
            Address: PickAddress(service.Addresses),
            Port: service.Port is > 0 and <= 65535 ? service.Port : null,
            Encryption: Encryption(Txt("api_encryption"), Txt("api_encryption_supported"), Txt("api_provisioning")),
            EsphomeVersion: Txt("version")));
    }

    /// <summary>The MAC an ESPHome service announces in its TXT (<c>mac</c>), normalized; null when absent.</summary>
    public static string? MacOf(LanServiceSeenV1 service)
    {
        if (!IsEspHome(service) || !service.Txt.TryGetValue("mac", out var raw)) return null;
        var mac = FirmwareTargetIds.NormalizeMac(raw);
        return mac.Length == 12 ? mac : null;
    }

    /// <summary>
    /// The board's <c>esphome/discover</c> reply → a sighting. Only a board built with the native API says
    /// <c>port</c>; one on MQTT alone is not an API board and gives nothing.
    /// </summary>
    public static EspHomeApiSighting? FromDiscoverReply(string payload)
    {
        if (string.IsNullOrWhiteSpace(payload)) return null;
        try
        {
            using var doc = JsonDocument.Parse(payload);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;
            if (Str(root, "mac") is not { } raw) return null;
            var mac = FirmwareTargetIds.NormalizeMac(raw);
            if (mac.Length != 12) return null;
            if (!root.TryGetProperty("port", out var p) || p.ValueKind != JsonValueKind.Number
                || !p.TryGetInt32(out var port) || port is <= 0 or > 65535)
                return null;

            var address = Str(root, "ip");
            return new EspHomeApiSighting(mac, new ApiBoardSighting(
                EspHomeApiFoundBy.Mqtt,
                Name: Str(root, "name"),
                FriendlyName: Str(root, "friendly_name"),
                Address: address is not null && IPAddress.TryParse(address, out _) ? address : null,
                Port: port,
                // The reply has no provisioning hint: "supported" alone does not say whether the board takes a key.
                Encryption: Encryption(Str(root, "api_encryption"), Str(root, "api_encryption_supported"), provisioning: null),
                EsphomeVersion: Str(root, "version")));
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// <c>api_encryption</c> — the board has a key; <c>api_encryption_supported</c> with <c>api_provisioning=zero-psk</c> —
    /// it takes one from whoever comes first; neither — no encryption in its firmware. "Supported" without the
    /// provisioning hint says nothing certain: null leaves the record as it was.
    /// </summary>
    internal static string? Encryption(string? encryption, string? supported, string? provisioning)
    {
        if (encryption is not null) return EspHomeApiEncryption.KeySet;
        if (supported is not null)
            return string.Equals(provisioning, "zero-psk", StringComparison.OrdinalIgnoreCase) ? EspHomeApiEncryption.ZeroPsk : null;
        return EspHomeApiEncryption.None;
    }

    /// <summary>The address to dial: IPv4 first (what the boards are reached at), link-local IPv6 never.</summary>
    internal static string? PickAddress(IEnumerable<string> addresses)
    {
        var parsed = addresses
            .Select(a => IPAddress.TryParse(a, out var ip) ? ip : null)
            .Where(ip => ip is not null && !ip.IsIPv6LinkLocal && !IPAddress.IsLoopback(ip))
            .ToList();
        return (parsed.FirstOrDefault(ip => ip!.AddressFamily == AddressFamily.InterNetwork) ?? parsed.FirstOrDefault())?.ToString();
    }

    private static bool IsEspHome(LanServiceSeenV1 service) =>
        string.Equals(service.ServiceType, LanServiceTypes.EspHome, StringComparison.OrdinalIgnoreCase);

    private static string? NullIfBlank(string? s) => string.IsNullOrWhiteSpace(s) ? null : s;

    private static string? Str(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(v.GetString())
            ? v.GetString()
            : null;
}

/// <summary>
/// Where sightings meet before they reach the record: the MQTT adapter and the lan-discovery subscription offer them,
/// the native-API adapter takes them one by one (<see cref="Reader"/>) and asks <see cref="Decide"/> what to do.
/// Keeps the record from being rewritten with the same thing every refresh, and mDNS ahead of MQTT for the address
/// (§7: manual → mDNS → MQTT; manual lives apart in the record anyway).
/// </summary>
public sealed class EspHomeApiSightingIntake
{
    /// <summary>The same sighting is written again only after this long (it refreshes "last seen").</summary>
    public static readonly TimeSpan RewriteAfter = TimeSpan.FromMinutes(10);

    /// <summary>While mDNS has given an address this recently, an MQTT address does not replace it.</summary>
    public static readonly TimeSpan MdnsAddressHolds = TimeSpan.FromMinutes(30);

    private sealed class Known
    {
        public ApiBoardSighting? LastWritten;
        public DateTimeOffset WrittenAt;
        public string? Address;
        public int? Port;
        public DateTimeOffset MdnsAddressAt = DateTimeOffset.MinValue;
        public bool Left;
    }

    private readonly TimeProvider _time;
    private readonly Dictionary<string, Known> _known = new(StringComparer.Ordinal);
    private readonly Channel<EspHomeApiSighting> _queue = Channel.CreateBounded<EspHomeApiSighting>(
        new BoundedChannelOptions(1024) { FullMode = BoundedChannelFullMode.DropOldest, SingleReader = true });
    private readonly Lock _gate = new();

    public EspHomeApiSightingIntake(TimeProvider? time = null) => _time = time ?? TimeProvider.System;

    public ChannelReader<EspHomeApiSighting> Reader => _queue.Reader;

    /// <summary>Hand a sighting in (any thread, never blocks; the oldest is dropped if nobody reads).</summary>
    public void Offer(EspHomeApiSighting? sighting)
    {
        if (sighting is not null) _queue.Writer.TryWrite(sighting);
    }

    /// <summary>The board's mDNS service left: the next time it shows up, its session is woken at once.</summary>
    public void Left(string mac)
    {
        lock (_gate)
        {
            if (_known.TryGetValue(mac, out var k)) k.Left = true;
        }
    }

    /// <summary>Writing <paramref name="sighting"/> failed: the next one is written whatever it says.</summary>
    public void WriteFailed(EspHomeApiSighting sighting)
    {
        lock (_gate)
        {
            if (_known.TryGetValue(sighting.Mac, out var k)) k.LastWritten = null;
        }
    }

    /// <summary>
    /// What to do with a sighting: <c>Write</c> — the sighting to record (null — nothing new),
    /// <c>Wake</c> — look at this board now (it is new here, moved, or came back).
    /// </summary>
    public (ApiBoardSighting? Write, bool Wake) Decide(EspHomeApiSighting sighting)
    {
        var now = _time.GetUtcNow();
        var seen = sighting.Seen;
        lock (_gate)
        {
            var first = !_known.TryGetValue(sighting.Mac, out var known);
            var k = known ?? new Known();
            if (first) _known[sighting.Mac] = k;

            if (seen.FoundBy == EspHomeApiFoundBy.Mdns && seen.Address is not null) k.MdnsAddressAt = now;
            else if (seen.FoundBy == EspHomeApiFoundBy.Mqtt && seen.Address is not null
                     && now - k.MdnsAddressAt < MdnsAddressHolds && seen.Address != k.Address)
                seen = seen with { Address = null, Port = null };

            var moved = seen.Address is not null && (seen.Address != k.Address || seen.Port != k.Port);
            var cameBack = k.Left && seen.FoundBy == EspHomeApiFoundBy.Mdns;
            if (seen.Address is not null)
            {
                k.Address = seen.Address;
                k.Port = seen.Port;
            }
            if (cameBack) k.Left = false;

            var write = !first && seen == k.LastWritten && now - k.WrittenAt < RewriteAfter ? null : seen;
            if (write is not null)
            {
                k.LastWritten = write;
                k.WrittenAt = now;
            }
            return (write, first || moved || cameBack);
        }
    }
}
