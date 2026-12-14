// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

namespace Domovoy.LanDiscovery;

using System.Net;

/// <summary>What the browser saw happen to one service on one network interface.</summary>
public enum LanAnnouncementKind
{
    Added,
    Changed,
    Removed,
}

/// <summary>
/// One announcement as the browser reports it: a service instance as seen on one network interface (a host with
/// two interfaces on the same LAN is seen twice).
/// </summary>
/// <param name="Txt">TXT strings as announced, <c>key=value</c> or a bare <c>key</c>.</param>
public sealed record LanAnnouncement(
    LanAnnouncementKind Kind,
    string ServiceType,
    string Instance,
    string? HostName,
    IReadOnlyList<IPAddress> Addresses,
    int Port,
    IReadOnlyList<string> Txt,
    string Interface);

/// <summary>The DNS-SD browser, behind a seam so the bookkeeping can be tested without a network.</summary>
public interface ILanBrowser
{
    /// <summary>Start browsing <paramref name="serviceTypes"/>; <paramref name="onAnnouncement"/> is called from the browser's threads.</summary>
    void Start(IReadOnlyList<string> serviceTypes, Action<LanAnnouncement> onAnnouncement);

    void Stop();
}
