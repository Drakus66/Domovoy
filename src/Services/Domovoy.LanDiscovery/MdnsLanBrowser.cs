// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

namespace Domovoy.LanDiscovery;

using Microsoft.Extensions.Options;

using Tmds.MDns;

/// <summary>
/// <see cref="ILanBrowser"/> over Tmds.MDns: queries every multicast-capable interface, follows interfaces that come
/// and go, and reports goodbyes and expired records as removals.
/// </summary>
internal sealed class MdnsLanBrowser : ILanBrowser
{
    private readonly ILogger<MdnsLanBrowser> _logger;
    private readonly LanDiscoveryOptions _options;
    private ServiceBrowser? _browser;

    public MdnsLanBrowser(ILogger<MdnsLanBrowser> logger, IOptions<LanDiscoveryOptions>? options = null)
    {
        _logger = logger;
        _options = options?.Value ?? new LanDiscoveryOptions();
    }

    public void Start(IReadOnlyList<string> serviceTypes, Action<LanAnnouncement> onAnnouncement)
    {
        if (_browser is not null) throw new InvalidOperationException("Already browsing.");

        var browser = new ServiceBrowser();
        // A service is dropped after Robustness unanswered queries, QueryInterval apart.
        browser.QueryParameters.QueryInterval = (int)Math.Clamp(_options.QueryInterval.TotalMilliseconds, 1000, 600_000);
        browser.QueryParameters.Robustness = Math.Clamp(_options.MissedQueriesToLeave, 1, 20);
        browser.ServiceAdded += (_, e) => Report(LanAnnouncementKind.Added, e.Announcement);
        browser.ServiceChanged += (_, e) => Report(LanAnnouncementKind.Changed, e.Announcement);
        browser.ServiceRemoved += (_, e) => Report(LanAnnouncementKind.Removed, e.Announcement);
        browser.NetworkInterfaceAdded += (_, e) =>
            _logger.LogInformation("Browsing on interface {Interface}", e.NetworkInterface?.Name);
        browser.NetworkInterfaceRemoved += (_, e) =>
            _logger.LogInformation("Interface {Interface} is gone", e.NetworkInterface?.Name);
        browser.StartBrowse(serviceTypes, useSynchronizationContext: false);
        _browser = browser;

        void Report(LanAnnouncementKind kind, ServiceAnnouncement a)
        {
            try
            {
                onAnnouncement(new LanAnnouncement(
                    kind,
                    a.Type ?? "",
                    a.Instance ?? "",
                    a.Hostname,
                    a.Addresses?.ToList() ?? new(),
                    a.Port,
                    a.Txt?.ToList() ?? new(),
                    a.NetworkInterface?.Id ?? ""));
            }
            catch (Exception ex)
            {
                // The browser's receive loop must not die over one odd record.
                _logger.LogWarning(ex, "Announcement of {Instance} dropped", a.Instance);
            }
        }
    }

    public void Stop()
    {
        _browser?.StopBrowse();
        _browser = null;
    }
}
