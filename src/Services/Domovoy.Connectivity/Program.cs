// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

namespace Domovoy.Connectivity;

using Services;
using Adapters;

using Domovoy.Common.Hosting;
using Domovoy.Common.Http;

internal static class Program
{
    static Task<int> Main(string[] args) => DomovoyHost.RunAsync(args, "ConnectivityService", async args =>
    {
        var builder = Host.CreateApplicationBuilder(args);

        // Bus, UI-issued restart, and — the worker host has no Kestrel of its own — Prometheus metrics on a
        // standalone server (:9090) so Prometheus can scrape this service like the others.
        builder.AddDomovoyService("connectivity-service", o => o.RabbitMqSection = "RabbitMq");

        // The DEVICE MQTT broker is a separate contour with its own settings, even when the reference
        // deployment happens to run both in the same container (section Mqtt → MQTT__* in compose).
        builder.Services.Configure<Configuration.DeviceBrokerOptions>(
            builder.Configuration.GetSection(Configuration.DeviceBrokerOptions.Section));

        // Last Zigbee bridge state/info, re-published by the adapter for late bus subscribers
        builder.Services.AddSingleton<ZigbeeBridgeCache>();

        // Register Adapters
        // Firmware inventory (Epic 4O phase 1): adapters report boards, the publisher puts them on the bus.
        builder.Services.AddSingleton<FirmwareInventoryPublisher>();
        builder.Services.AddHostedService(sp => sp.GetRequiredService<FirmwareInventoryPublisher>());

        builder.Services.AddSingleton<IProtocolAdapter, DomovoyNativeAdapter>();
        builder.Services.AddSingleton<IProtocolAdapter, Zigbee2MqttAdapter>();
        // Which channel speaks for an ESPHome board that both MQTT and the native API reach (Epic 4Q).
        builder.Services.AddSingleton<EspHomeApi.EspHomeChannelArbiter>();
        // Where the native-API boards are (Ш3 §7): MQTT discover replies and lan-discovery's mDNS meet here.
        builder.Services.AddSingleton<EspHomeApi.EspHomeApiSightingIntake>(_ => new EspHomeApi.EspHomeApiSightingIntake());
        builder.Services.AddSingleton<IProtocolAdapter, EspHomeMqttAdapter>(); // Epic 2J: ESP32/ESP8266 via ESPHome + MQTT

        // ESPHome boards over their native API (Epic 4Q, Ш3): the boards and keys live in db-gateway.
        builder.Services.Configure<EspHomeApi.EspHomeApiAdapterOptions>(
            builder.Configuration.GetSection(EspHomeApi.EspHomeApiAdapterOptions.Section));
        builder.Services.AddDbGatewayClient<EspHomeApi.EspHomeApiBoardsClient>(sp =>
            sp.GetRequiredService<Microsoft.Extensions.Options.IOptions<EspHomeApi.EspHomeApiAdapterOptions>>().Value.DbGatewayBaseUrl);
        builder.Services.AddTransient<EspHomeApi.IEspHomeApiBoards>(sp => sp.GetRequiredService<EspHomeApi.EspHomeApiBoardsClient>());
        builder.Services.AddHostedService<EspHomeApi.EspHomeApiAdapter>();

        // Add Adapter Manager (Connectivity Service)
        builder.Services.AddHostedService<AdapterManager>();

        await builder.Build().RunAsync();
    });
}
