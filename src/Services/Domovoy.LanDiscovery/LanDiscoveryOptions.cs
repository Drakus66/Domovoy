// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

namespace Domovoy.LanDiscovery;

using Domovoy.Contracts.Lan;

/// <summary>Settings of lan-discovery (section <c>LanDiscovery</c>, env <c>LANDISCOVERY__*</c>).</summary>
public sealed class LanDiscoveryOptions
{
    public const string Section = "LanDiscovery";

    /// <summary>DNS-SD types to browse, without the domain.</summary>
    public List<string> ServiceTypes { get; set; } = new() { LanServiceTypes.EspHome };

    /// <summary>
    /// How often the browser asks the network who is there. A service that leaves without a goodbye is noticed by
    /// not answering these questions.
    /// </summary>
    public TimeSpan QueryInterval { get; set; } = TimeSpan.FromSeconds(15);

    /// <summary>
    /// Unanswered questions in a row before a service counts as gone: about <see cref="QueryInterval"/> × this. A board
    /// on Wi-Fi loses a multicast packet now and then; the library's own 2 × 10 s made such boards come and go.
    /// </summary>
    public int MissedQueriesToLeave { get; set; } = 4;

    /// <summary>
    /// How often every live service is reported again, so a subscriber that started later (or lost its queue)
    /// learns the network without waiting for a board to reboot.
    /// </summary>
    public TimeSpan RefreshInterval { get; set; } = TimeSpan.FromMinutes(10);

    /// <summary>File touched while the worker is healthy (the compose healthcheck looks at its age). Empty — none.</summary>
    public string? HeartbeatFile { get; set; } = "/tmp/lan-discovery.alive";

    /// <summary>How often the heartbeat file is touched.</summary>
    public TimeSpan HeartbeatInterval { get; set; } = TimeSpan.FromSeconds(30);
}
