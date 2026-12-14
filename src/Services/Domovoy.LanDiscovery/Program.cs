// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

namespace Domovoy.LanDiscovery;

using Domovoy.Common.Hosting;

/// <summary>
/// lan-discovery (Epic 4Q, Ш3 П5): browses DNS-SD on the home network and reports what it sees on the bus.
/// mDNS is multicast and does not cross the docker bridge, so this one small service runs on the host network
/// and nothing else has to.
/// </summary>
internal static class Program
{
    static Task<int> Main(string[] args) => DomovoyHost.RunAsync(args, "LanDiscovery", async args =>
    {
        var builder = Host.CreateApplicationBuilder(args);

        // No metrics server: on the host network :9090 would collide with whatever else the host runs, and there is
        // nothing here worth a Prometheus series. Alive is the heartbeat file the worker keeps fresh.
        builder.AddDomovoyService("lan-discovery", o =>
        {
            o.RabbitMqSection = "RabbitMq";
            o.MetricsPort = null;
        });

        builder.Services.Configure<LanDiscoveryOptions>(builder.Configuration.GetSection(LanDiscoveryOptions.Section));
        builder.Services.AddSingleton<ILanBrowser, MdnsLanBrowser>();
        builder.Services.AddSingleton(TimeProvider.System);
        builder.Services.AddHostedService<LanDiscoveryWorker>();

        await builder.Build().RunAsync();
    });
}
