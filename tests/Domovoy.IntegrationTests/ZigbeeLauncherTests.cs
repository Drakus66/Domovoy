// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

using System.Net;
using System.Text;

using Domovoy.ApiGateway.Hubs;
using Domovoy.ApiGateway.Services;

using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Logging.Abstractions;

using Xunit;

namespace Domovoy.IntegrationTests;

/// <summary>
/// Шлюз ↔ запускатель Zigbee2MQTT (стик plug-and-play, rest-api 10): JSON запускателя (src/Bridges/Zigbee2Mqtt,
/// <c>Launcher.view()</c>) читается шлюзом без потерь, отказ запускателя доходит до UI с его причиной, а
/// молчание — состоянием <c>unavailable</c>, не исключением.
/// </summary>
public sealed class ZigbeeLauncherTests
{
    // Ровно то, что отдаёт GET /state запускателя: стик вынут, выбор помнится, рядом воткнута плата ESP32.
    private const string LauncherState = """
        {
          "state": "absent",
          "reason": null,
          "since": "2026-12-13T18:00:00.000Z",
          "selected": {
            "kind": "usb", "label": "Sonoff Zigbee 3.0 USB Dongle Plus V2", "adapter": "ember",
            "ident": "usb:10c4:ea60:6678:00", "address": null, "source": "auto", "present": false
          },
          "port": null,
          "candidates": [
            { "ident": "usb:303a:1001:x:00", "device": "/dev/ttyACM0", "label": "USB JTAG/serial debug unit",
              "manufacturer": "Espressif", "product": "USB JTAG/serial debug unit", "vendorId": "303a",
              "productId": "1001", "match": "unknown", "adapter": null }
          ],
          "error": null,
          "retryAt": null,
          "configAdapter": "ember",
          "launcherVersion": "1.0.0",
          "zigbee2mqttVersion": "2.7.1"
        }
        """;

    [Fact]
    public async Task State_FromTheLauncher_IsReadWhole()
    {
        var client = new ZigbeeLauncherClient(new Factory(new Stub(_ => Json(HttpStatusCode.OK, LauncherState))));

        var state = await client.GetStateAsync(CancellationToken.None);

        Assert.NotNull(state);
        Assert.Equal("absent", state!.State);
        Assert.Equal("ember", state.Selected!.Adapter);
        Assert.False(state.Selected.Present);
        Assert.Equal("usb", state.Selected.Kind);
        var esp = Assert.Single(state.Candidates);
        Assert.Equal("unknown", esp.Match);
        Assert.Equal("/dev/ttyACM0", esp.Device);
        Assert.Equal("2.7.1", state.Zigbee2mqttVersion);
    }

    [Fact]
    public async Task SilentLauncher_IsNoState_NotAnException()
    {
        var client = new ZigbeeLauncherClient(new Factory(new Stub(_ => throw new HttpRequestException("no such host"))));

        Assert.Null(await client.GetStateAsync(CancellationToken.None));

        var result = await client.ForgetAsync(CancellationToken.None);
        Assert.Null(result.State);
        Assert.Equal(503, result.StatusCode);
    }

    [Fact]
    public async Task Refusal_CarriesTheLaunchersReason()
    {
        string? sent = null;
        var client = new ZigbeeLauncherClient(new Factory(new Stub(req =>
        {
            Assert.Equal("/select", req.RequestUri!.AbsolutePath);
            sent = req.Content!.ReadAsStringAsync().Result;
            return Json(HttpStatusCode.BadRequest, """{"error":"adapter type is required for this device"}""");
        })));

        var result = await client.SelectAsync(new { kind = "usb", ident = "usb:1a86:7523:@1-3:00", adapter = (string?)null },
            CancellationToken.None);

        Assert.Equal(400, result.StatusCode);
        Assert.Equal("adapter type is required for this device", result.Error);
        Assert.Contains("\"ident\":\"usb:1a86:7523:@1-3:00\"", sent);
    }

    [Fact]
    public async Task Monitor_TellsBrowsersOnlyAboutChanges()
    {
        var hub = new RecordingHub();
        var monitor = new ZigbeeAdapterMonitor(
            new ZigbeeLauncherClient(new Factory(new Stub(_ => Json(HttpStatusCode.OK, LauncherState)))),
            hub, NullLogger<ZigbeeAdapterMonitor>.Instance);

        Assert.Equal(ZigbeeAdapterState.Unavailable, monitor.Current.State);

        var running = new ZigbeeAdapterState { State = "running", Port = "/dev/ttyUSB0" };
        await monitor.PublishAsync(running, CancellationToken.None);
        await monitor.PublishAsync(running with { }, CancellationToken.None);
        await monitor.PublishAsync(ZigbeeAdapterState.NotAvailable, CancellationToken.None);

        Assert.Equal(new[] { "ZigbeeAdapterStateChanged", "ZigbeeAdapterStateChanged" }, hub.Sent);
        Assert.Equal(ZigbeeAdapterState.Unavailable, monitor.Current.State);
    }

    private static HttpResponseMessage Json(HttpStatusCode code, string body) =>
        new(code) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private sealed class Stub(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            Task.FromResult(respond(request));
    }

    private sealed class Factory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false)
        {
            BaseAddress = new Uri("http://zigbee2mqtt:8099/"),
        };
    }

    private sealed class RecordingHub : IHubContext<DeviceHub>, IHubClients, IClientProxy
    {
        public List<string> Sent { get; } = new();
        IHubClients IHubContext<DeviceHub>.Clients => this;
        IGroupManager IHubContext<DeviceHub>.Groups => throw new NotSupportedException();

        public Task SendCoreAsync(string method, object?[] args, CancellationToken ct = default)
        {
            Sent.Add(method);
            return Task.CompletedTask;
        }

        IClientProxy IHubClients<IClientProxy>.All => this;
        IClientProxy IHubClients<IClientProxy>.AllExcept(IReadOnlyList<string> excludedConnectionIds) => this;
        IClientProxy IHubClients<IClientProxy>.Client(string connectionId) => this;
        IClientProxy IHubClients<IClientProxy>.Clients(IReadOnlyList<string> connectionIds) => this;
        IClientProxy IHubClients<IClientProxy>.Group(string groupName) => this;
        IClientProxy IHubClients<IClientProxy>.GroupExcept(string groupName, IReadOnlyList<string> excludedConnectionIds) => this;
        IClientProxy IHubClients<IClientProxy>.Groups(IReadOnlyList<string> groupNames) => this;
        IClientProxy IHubClients<IClientProxy>.User(string userId) => this;
        IClientProxy IHubClients<IClientProxy>.Users(IReadOnlyList<string> userIds) => this;
    }
}
