// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

namespace Domovoy.Contracts.Lan;

// Services on the home network (Epic 4Q, step Ш3 П5). mDNS multicast does not cross the docker bridge, so the
// lan-discovery helper browses DNS-SD from the host network and puts what it sees on the bus; whoever needs it
// (Connectivity for ESPHome boards, later the 4R plugins and Matter) subscribes instead of running its own browser.

/// <summary>
/// A DNS-SD service seen on the home network, or gone from it (message type <c>domovoy.lan.service.seen.v1</c>).
/// Sent when it appears or changes, again for every live service at a fixed interval, and once with
/// <paramref name="Gone"/> when it leaves.
/// </summary>
/// <param name="ServiceType">DNS-SD type without the domain, e.g. <c>_esphomelib._tcp</c>.</param>
/// <param name="Instance">Instance name — for ESPHome the node name.</param>
/// <param name="HostName">Host name without <c>.local</c>, when announced.</param>
/// <param name="Addresses">Addresses of the host, IPv4 first.</param>
/// <param name="Port">Port of the service.</param>
/// <param name="Txt">TXT records, key → value (a key without <c>=</c> has an empty value).</param>
/// <param name="SeenUtc">When the helper saw it.</param>
/// <param name="Gone">The service left (goodbye or expired); the other fields are its last known values.</param>
public sealed record LanServiceSeenV1(
    string ServiceType,
    string Instance,
    string? HostName,
    IReadOnlyList<string> Addresses,
    int Port,
    IReadOnlyDictionary<string, string> Txt,
    DateTime SeenUtc,
    bool Gone = false);

/// <summary>DNS-SD service types the house knows.</summary>
public static class LanServiceTypes
{
    /// <summary>ESPHome's native API (TXT: <c>mac</c>, <c>version</c>, <c>friendly_name</c>, <c>api_encryption*</c>…).</summary>
    public const string EspHome = "_esphomelib._tcp";
}
