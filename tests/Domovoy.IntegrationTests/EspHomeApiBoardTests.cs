// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;

using Domovoy.Contracts.EspHome;
using Domovoy.Contracts.Messaging;
using Domovoy.DbGateway.Endpoints;
using Domovoy.DbGateway.Stores;
using Domovoy.DbGateway.Stores.Mongo;
using Domovoy.MessageBus;

using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

using MongoDB.Bson;
using MongoDB.Driver;

using Xunit;

namespace Domovoy.IntegrationTests;

/// <summary>Boards on ESPHome's native API (Epic 4Q, Ш3 П2): the rules of the HTTP shape, without a database.</summary>
public sealed class EspHomeApiBoardRulesTests
{
    [Theory]
    [InlineData("A0:B1:C2:D3:E4:F5", "a0b1c2d3e4f5")]
    [InlineData("a0-b1-c2-d3-e4-f5", "a0b1c2d3e4f5")]
    [InlineData("a0b1c2d3e4f5", "a0b1c2d3e4f5")]
    [InlineData("a0b1c2d3e4", null)]
    [InlineData("a0b1c2d3e4f5a6", null)]
    [InlineData("a0b1c2d3e4fz", null)]
    [InlineData("../../x", null)]
    public void Mac_IsTwelveHexDigits_InEspHomesForm(string raw, string? expected) =>
        Assert.Equal(expected, EspHomeApiBoardEndpoints.Mac(raw));

    [Fact]
    public void Key_IsBase64OfThirtyTwoBytes()
    {
        var key = Convert.ToBase64String(Enumerable.Range(1, 32).Select(i => (byte)i).ToArray());

        Assert.Equal(key, EspHomeApiBoardEndpoints.NormalizeKey(key));
        Assert.Equal(key, EspHomeApiBoardEndpoints.NormalizeKey($"  {key}\n"));
        Assert.Null(EspHomeApiBoardEndpoints.NormalizeKey(Convert.ToBase64String(new byte[31])));
        Assert.Null(EspHomeApiBoardEndpoints.NormalizeKey(Convert.ToBase64String(new byte[33])));
        Assert.Null(EspHomeApiBoardEndpoints.NormalizeKey("not base64!"));
        Assert.Null(EspHomeApiBoardEndpoints.NormalizeKey(""));
        Assert.Null(EspHomeApiBoardEndpoints.NormalizeKey(null));
    }

    [Theory]
    [InlineData("192.168.1.40", true)]
    [InlineData("boiler-room.local", true)]
    [InlineData("fe80::1", true)]
    [InlineData("http://192.168.1.40", false)]
    [InlineData("192.168.1.40:6053", false)]
    [InlineData("host/path", false)]
    [InlineData("", false)]
    public void Address_IsAHostOrAnIp_Only(string address, bool valid) =>
        Assert.Equal(valid, EspHomeApiBoardEndpoints.ValidAddress(address));

    [Fact]
    public void ProbeId_IsStablePerAddress_AndSafeInAPath()
    {
        var id = MongoEspHomeApiBoardStore.ProbeId("FE80::1%eth0", 6053);

        Assert.Equal(id, MongoEspHomeApiBoardStore.ProbeId("fe80::1%eth0", 6053));
        Assert.NotEqual(id, MongoEspHomeApiBoardStore.ProbeId("fe80::1%eth0", 6054));
        Assert.Matches("^[0-9a-f]{16}$", id);
    }

    [Fact]
    public void ChangeEvent_HasARoute_AndOnlyTheCoreSendsIt()
    {
        var route = BusRoutes.For(MessageTypes.EspHomeApiBoardsChanged);

        Assert.NotNull(route);
        Assert.Equal(BusTopology.EventsExchange, route!.Exchange);
        Assert.Equal(BusTopology.EspHomeApiBoardsChangedKey, route.RoutingKey);
        Assert.Contains(MessageTypes.EspHomeApiBoardsChanged, BusRoutes.CoreOnly);
    }
}

/// <summary>The board store against real Mongo (Epic 4Q, Ш3 П2; storage seam of 3H).</summary>
[Collection("infra")]
[Trait("Category", "Infra")]
public sealed class EspHomeApiBoardStoreTests
{
    private static readonly DateTime T0 = new(2026, 12, 14, 8, 0, 0, DateTimeKind.Utc);

    private readonly InfraFixture _fx;
    public EspHomeApiBoardStoreTests(InfraFixture fx) => _fx = fx;

    private static string NewMac() => Guid.NewGuid().ToString("N")[..12];
    private static string NewKey() => Convert.ToBase64String(Guid.NewGuid().ToByteArray().Concat(Guid.NewGuid().ToByteArray()).ToArray());

    [Fact]
    public async Task Seen_CreatesAFoundBoard_AndLaterSightingsAddWithoutErasing()
    {
        var store = new MongoEspHomeApiBoardStore(_fx.Db);
        var mac = NewMac();

        var first = await store.RecordSeenAsync(mac, new EspHomeApiSighting(EspHomeApiFoundBy.Mdns, Name: "boiler",
            FriendlyName: "Котельная", Address: "192.168.1.40", Port: 6053, Encryption: EspHomeApiEncryption.ZeroPsk,
            EsphomeVersion: "2026.11.3"), T0);
        Assert.False(first.Adopted);
        Assert.Equal(EspHomeApiBoardStates.Found, first.State);
        Assert.Equal(T0, first.FirstSeenUtc);

        var second = await store.RecordSeenAsync(mac,
            new EspHomeApiSighting(EspHomeApiFoundBy.Mqtt, Address: "192.168.1.41"), T0.AddMinutes(5));
        Assert.Equal(["mdns", "mqtt"], second.FoundBy);
        Assert.Equal("192.168.1.41", second.Address);
        Assert.Equal("Котельная", second.FriendlyName); // not in the sighting — kept
        Assert.Equal(EspHomeApiEncryption.ZeroPsk, second.Encryption);
        Assert.Equal(T0, second.FirstSeenUtc);
        Assert.Equal(T0.AddMinutes(5), second.LastSeenUtc);

        // The same source again does not repeat itself.
        var third = await store.RecordSeenAsync(mac, new EspHomeApiSighting(EspHomeApiFoundBy.Mdns), T0.AddMinutes(6));
        Assert.Equal(["mdns", "mqtt"], third.FoundBy);

        await store.DeleteAsync(mac);
    }

    [Fact]
    public async Task GivingAKey_PendingFirst_CommitOnlyTheSameKey()
    {
        var store = new MongoEspHomeApiBoardStore(_fx.Db);
        var mac = NewMac();
        await store.RecordSeenAsync(mac, new EspHomeApiSighting(EspHomeApiFoundBy.Manual), T0);
        Assert.True(await store.SetAdoptedAsync(mac, true, T0));

        var key = NewKey();
        Assert.True(await store.SetPendingKeyAsync(mac, key, T0));
        var pending = await store.GetAsync(mac);
        Assert.Equal(key, pending!.PendingKey);
        Assert.Null(pending.Key);

        Assert.False(await store.CommitPendingKeyAsync(mac, NewKey(), T0)); // not the key that went to the board
        Assert.True(await store.CommitPendingKeyAsync(mac, key, T0.AddSeconds(1)));

        var board = await store.GetAsync(mac);
        Assert.Equal(key, board!.Key);
        Assert.Equal(EspHomeApiKeySources.Provisioned, board.KeySource);
        Assert.Null(board.PendingKey);
        Assert.False(await store.CommitPendingKeyAsync(mac, key, T0)); // nothing pending any more

        await store.DeleteAsync(mac);
    }

    [Fact]
    public async Task EnteredKey_ReplacesPending_AndAdopts()
    {
        var store = new MongoEspHomeApiBoardStore(_fx.Db);
        var mac = NewMac();
        await store.RecordSeenAsync(mac, new EspHomeApiSighting(EspHomeApiFoundBy.Mdns), T0);
        await store.SetPendingKeyAsync(mac, NewKey(), T0);

        var entered = NewKey();
        Assert.True(await store.SetEnteredKeyAsync(mac, entered, T0));

        var board = await store.GetAsync(mac);
        Assert.True(board!.Adopted);
        Assert.Equal(entered, board.Key);
        Assert.Equal(EspHomeApiKeySources.Entered, board.KeySource);
        Assert.Null(board.PendingKey);

        Assert.True(await store.ClearPendingKeyAsync(mac, T0));
        Assert.True(await store.DeleteAsync(mac));
        Assert.Null(await store.GetAsync(mac));
        Assert.False(await store.SetEnteredKeyAsync(mac, entered, T0)); // forgotten: nothing to change
    }

    [Fact]
    public async Task Status_KeepsWhatItDoesNotSay_AndUnknownBoardIsReported()
    {
        var store = new MongoEspHomeApiBoardStore(_fx.Db);
        var mac = NewMac();
        await store.RecordSeenAsync(mac, new EspHomeApiSighting(EspHomeApiFoundBy.Mdns, EsphomeVersion: "2026.11.3"), T0);

        Assert.True(await store.SetStatusAsync(mac, new EspHomeApiStatus(EspHomeApiBoardStates.KeyRejected,
            LastError: "Handshake MAC failure", Encryption: EspHomeApiEncryption.KeySet), T0.AddMinutes(1)));
        var rejected = await store.GetAsync(mac);
        Assert.Equal(EspHomeApiBoardStates.KeyRejected, rejected!.State);
        Assert.Equal("Handshake MAC failure", rejected.LastError);
        Assert.Equal(EspHomeApiEncryption.KeySet, rejected.Encryption);
        Assert.Equal("2026.11.3", rejected.EsphomeVersion);

        Assert.True(await store.SetStatusAsync(mac, new EspHomeApiStatus(EspHomeApiBoardStates.Connected,
            ApiVersion: "1.19", OutgoingSupported: true), T0.AddMinutes(2)));
        var connected = await store.GetAsync(mac);
        Assert.Null(connected!.LastError); // a new status clears the old error
        Assert.Equal("1.19", connected.ApiVersion);
        Assert.True(connected.OutgoingSupported);
        Assert.Equal(T0.AddMinutes(2), connected.LastSeenUtc);

        Assert.False(await store.SetStatusAsync(NewMac(), new EspHomeApiStatus(EspHomeApiBoardStates.Connected), T0));
        await store.DeleteAsync(mac);
    }

    [Fact]
    public async Task ManualAddress_IsSeparateFromTheFoundOne_AndClears()
    {
        var store = new MongoEspHomeApiBoardStore(_fx.Db);
        var mac = NewMac();
        await store.RecordSeenAsync(mac, new EspHomeApiSighting(EspHomeApiFoundBy.Mqtt, Address: "10.0.0.5"), T0);

        Assert.True(await store.SetManualAddressAsync(mac, "boiler.lan", 6053, T0));
        var set = await store.GetAsync(mac);
        Assert.Equal("boiler.lan", set!.ManualAddress);
        Assert.Equal(6053, set.ManualPort);
        Assert.Equal("10.0.0.5", set.Address);
        Assert.Contains(EspHomeApiFoundBy.Manual, set.FoundBy);

        Assert.True(await store.SetManualAddressAsync(mac, null, 6053, T0));
        var cleared = await store.GetAsync(mac);
        Assert.Null(cleared!.ManualAddress);
        Assert.Null(cleared.ManualPort);

        await store.DeleteAsync(mac);
    }

    [Fact]
    public async Task Probe_AskingAgainRestartsIt_FailureIsKept()
    {
        var store = new MongoEspHomeApiBoardStore(_fx.Db);
        var address = $"probe-{Guid.NewGuid():N}.lan";

        var probe = await store.AddProbeAsync(address, 6053, T0);
        Assert.True(await store.FailProbeAsync(probe.Id, "nothing listens", T0.AddSeconds(10)));
        var failed = (await store.ListProbesAsync()).Single(p => p.Id == probe.Id);
        Assert.Equal("nothing listens", failed.LastError);

        var again = await store.AddProbeAsync(address, 6053, T0.AddMinutes(1));
        Assert.Equal(probe.Id, again.Id);
        var restarted = (await store.ListProbesAsync()).Single(p => p.Id == probe.Id);
        Assert.Null(restarted.LastError);
        Assert.Equal(T0.AddMinutes(1), restarted.RequestedUtc);

        Assert.True(await store.DeleteProbeAsync(probe.Id));
        Assert.False(await store.DeleteProbeAsync(probe.Id));
    }
}

/// <summary>
/// The DbGateway routes of API boards over real HTTP, on the real store, with the bus replaced by a recorder: what
/// the owner changes is announced without secrets, the list never carries a key, Connectivity's writes land.
/// </summary>
[Collection("infra")]
[Trait("Category", "Infra")]
public sealed class EspHomeApiBoardEndpointTests
{
    private readonly InfraFixture _fx;
    public EspHomeApiBoardEndpointTests(InfraFixture fx) => _fx = fx;

    private static string NewMac() => Guid.NewGuid().ToString("N")[..12];

    [Fact]
    public async Task OwnerChanges_AreAnnounced_KeysStayOffTheListAndTheBus()
    {
        await using var host = await BoardsHost.StartAsync(_fx.Db);
        var mac = NewMac();
        var key = Convert.ToBase64String(Enumerable.Range(0, 32).Select(i => (byte)(i * 7)).ToArray());

        // Connectivity found it.
        var seen = await host.Http.PutAsJsonAsync($"{EspHomeApiBoardEndpoints.Prefix}/{mac}/seen",
            new { foundBy = "mdns", name = "boiler", address = "192.168.1.40", port = 6053, encryption = "key_set" });
        Assert.Equal(HttpStatusCode.OK, seen.StatusCode);
        Assert.Empty(host.Bus.Published); // Connectivity's own writes are not echoed back to it

        // The owner enters the key in the colon form a user may paste the MAC in.
        var macWithColons = string.Join(':', Enumerable.Range(0, 6).Select(i => mac.Substring(i * 2, 2))).ToUpperInvariant();
        Assert.Equal(HttpStatusCode.NoContent,
            (await host.Http.PutAsJsonAsync($"{EspHomeApiBoardEndpoints.Prefix}/{macWithColons}/key", new { key })).StatusCode);

        var published = Assert.Single(host.Bus.Published);
        Assert.Equal(BusTopology.EventsExchange, published.Exchange);
        Assert.Equal(BusTopology.EspHomeApiBoardsChangedKey, published.RoutingKey);
        var envelope = Assert.IsType<Envelope<EspHomeApiBoardsChangedV1>>(published.Message);
        Assert.Equal(MessageTypes.EspHomeApiBoardsChanged, envelope.Type);
        Assert.Equal(mac, envelope.Data!.Mac);
        Assert.DoesNotContain(key, JsonSerializer.Serialize(envelope));

        var list = await host.Http.GetStringAsync(EspHomeApiBoardEndpoints.Prefix);
        Assert.DoesNotContain(key, list);
        var view = JsonDocument.Parse(list).RootElement.EnumerateArray().Single(e => e.GetProperty("mac").GetString() == mac);
        Assert.True(view.GetProperty("hasKey").GetBoolean());
        Assert.True(view.GetProperty("adopted").GetBoolean());
        Assert.Equal("entered", view.GetProperty("keySource").GetString());

        var shown = await host.Http.GetFromJsonAsync<JsonElement>($"{EspHomeApiBoardEndpoints.Prefix}/{mac}/key");
        Assert.Equal(key, shown.GetProperty("key").GetString());

        Assert.Equal(HttpStatusCode.NoContent,
            (await host.Http.PostAsync($"{EspHomeApiBoardEndpoints.Prefix}/{mac}/disconnect", null)).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent,
            (await host.Http.DeleteAsync($"{EspHomeApiBoardEndpoints.Prefix}/{mac}")).StatusCode);
        Assert.Equal(3, host.Bus.Published.Count);
        Assert.Equal(HttpStatusCode.NotFound,
            (await host.Http.GetAsync($"{EspHomeApiBoardEndpoints.Prefix}/{mac}")).StatusCode);
    }

    [Fact]
    public async Task BadInput_IsRefused_AndUnknownBoardsAreNotCreatedByTheOwner()
    {
        await using var host = await BoardsHost.StartAsync(_fx.Db);
        var p = EspHomeApiBoardEndpoints.Prefix;
        var mac = NewMac();

        Assert.Equal(HttpStatusCode.BadRequest, (await host.Http.PutAsJsonAsync($"{p}/nonsense/key", new { key = "x" })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await host.Http.PutAsJsonAsync($"{p}/{mac}/key", new { key = "short" })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest,
            (await host.Http.PutAsJsonAsync($"{p}/{mac}/seen", new { foundBy = "telepathy" })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest,
            (await host.Http.PutAsJsonAsync($"{p}/{mac}/status", new { state = "happy" })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest,
            (await host.Http.PostAsJsonAsync($"{p}/probes", new { address = "http://x" })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest,
            (await host.Http.PutAsJsonAsync($"{p}/{mac}/address", new { address = "10.0.0.1", port = 70000 })).StatusCode);

        // The owner adopts, keys and addresses boards the house has seen — never makes one up.
        Assert.Equal(HttpStatusCode.NotFound, (await host.Http.PostAsync($"{p}/{mac}/connect", null)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound,
            (await host.Http.PutAsJsonAsync($"{p}/{mac}/status", new { state = "connected" })).StatusCode);
        Assert.Empty(host.Bus.Published);
        Assert.Null(await new MongoEspHomeApiBoardStore(_fx.Db).GetAsync(mac));
    }

    [Fact]
    public async Task ProvisioningAndProbe_OverHttp()
    {
        await using var host = await BoardsHost.StartAsync(_fx.Db);
        var p = EspHomeApiBoardEndpoints.Prefix;
        var mac = NewMac();
        var key = Convert.ToBase64String(Enumerable.Range(0, 32).Select(i => (byte)(255 - i)).ToArray());

        // «Добавить по адресу» — a probe, announced with no MAC: read everything again.
        var probe = await (await host.Http.PostAsJsonAsync($"{p}/probes", new { address = "192.168.1.77" }))
            .Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(6053, probe.GetProperty("port").GetInt32());
        var announced = Assert.IsType<Envelope<EspHomeApiBoardsChangedV1>>(Assert.Single(host.Bus.Published).Message);
        Assert.Null(announced.Data!.Mac);

        // Connectivity tried it, learnt the MAC, recorded the board and closed the probe.
        await host.Http.PutAsJsonAsync($"{p}/{mac}/seen", new { foundBy = "manual", address = "192.168.1.77", encryption = "zero_psk" });
        Assert.Equal(HttpStatusCode.NoContent,
            (await host.Http.DeleteAsync($"{p}/probes/{probe.GetProperty("id").GetString()}")).StatusCode);

        // The owner adopts; Connectivity gives the board a key: pending → sent → commit.
        await host.Http.PostAsync($"{p}/{mac}/connect", null);
        Assert.Equal(HttpStatusCode.NoContent, (await host.Http.PutAsJsonAsync($"{p}/{mac}/pending-key", new { key })).StatusCode);
        var midway = await host.Http.GetFromJsonAsync<JsonElement>($"{p}/{mac}/key");
        Assert.Equal(key, midway.GetProperty("pendingKey").GetString());
        Assert.Equal(HttpStatusCode.NoContent,
            (await host.Http.PostAsJsonAsync($"{p}/{mac}/pending-key/commit", new { key })).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict,
            (await host.Http.PostAsJsonAsync($"{p}/{mac}/pending-key/commit", new { key })).StatusCode);

        var done = await host.Http.GetFromJsonAsync<JsonElement>($"{p}/{mac}/key");
        Assert.Equal(key, done.GetProperty("key").GetString());
        Assert.Equal("provisioned", done.GetProperty("keySource").GetString());
        Assert.Equal(JsonValueKind.Null, done.GetProperty("pendingKey").ValueKind);

        Assert.Equal(HttpStatusCode.NoContent,
            (await host.Http.PutAsJsonAsync($"{p}/{mac}/status", new { state = "connected", apiVersion = "1.19" })).StatusCode);
        var board = await host.Http.GetFromJsonAsync<JsonElement>($"{p}/{mac}");
        Assert.Equal("connected", board.GetProperty("state").GetString());

        await new MongoEspHomeApiBoardStore(_fx.Db).DeleteAsync(mac);
    }

    /// <summary>The board routes alone on Kestrel (loopback, free port), on the real store and a recording bus.</summary>
    private sealed class BoardsHost : IAsyncDisposable
    {
        private readonly WebApplication _app;

        private BoardsHost(WebApplication app, RecordingBus bus)
        {
            _app = app;
            Bus = bus;
            Http = new HttpClient { BaseAddress = new Uri(app.Urls.First()) };
        }

        public HttpClient Http { get; }
        public RecordingBus Bus { get; }

        public static async Task<BoardsHost> StartAsync(IMongoDatabase db)
        {
            var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Production" });
            builder.WebHost.UseUrls("http://127.0.0.1:0");
            builder.Logging.ClearProviders();
            var bus = new RecordingBus();
            builder.Services.AddSingleton<IEspHomeApiBoardStore>(new MongoEspHomeApiBoardStore(db));
            builder.Services.AddSingleton<IMessageBus>(bus);
            var app = builder.Build();
            app.MapEspHomeApiBoardEndpoints();
            await app.StartAsync();
            return new BoardsHost(app, bus);
        }

        public async ValueTask DisposeAsync()
        {
            Http.Dispose();
            await _app.StopAsync();
            await _app.DisposeAsync();
        }
    }

    private sealed class RecordingBus : IMessageBus
    {
        public ConcurrentQueue<(string Exchange, string RoutingKey, object? Message)> Published { get; } = new();

        public Task PublishAsync<T>(string exchange, string routingKey, T message, CancellationToken cancellationToken = default)
        {
            Published.Enqueue((exchange, routingKey, message));
            return Task.CompletedTask;
        }

        public Task SubscribeAsync<T>(string queue, string exchange, string routingKey, Func<T, Task> handler,
            CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task UnsubscribeAsync(string queue, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public void Dispose() { }
    }
}

/// <summary>The api-gateway side of API boards: only the admin, and only the owner's routes go upstream.</summary>
public sealed class EspHomeApiGatewayTests
{
    [Theory]
    [InlineData("GET", "/api/firmware/api-boards")]
    [InlineData("GET", "/api/firmware/api-boards/a0b1c2d3e4f5/key")]
    [InlineData("PUT", "/api/firmware/api-boards/a0b1c2d3e4f5/key")]
    [InlineData("POST", "/api/firmware/api-boards/a0b1c2d3e4f5/connect")]
    [InlineData("POST", "/api/firmware/api-boards/probes")]
    public async Task OnlyTheAdmin_ReachesTheBoards(string method, string path)
    {
        await using var host = await GatewayTestHost.StartAsync();
        var verb = new HttpMethod(method);

        Assert.Equal(HttpStatusCode.Unauthorized, (await host.SendAsync(verb, path, token: null)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await host.SendAsync(verb, path, host.TokenFor("resident"))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await host.SendAsync(verb, path, host.TokenFor("kiosk"))).StatusCode);
        Assert.Empty(host.Upstreams.Calls);

        Assert.Equal(HttpStatusCode.OK, (await host.SendAsync(verb, path, host.TokenFor("admin"))).StatusCode);
        var call = Assert.Single(host.Upstreams.Calls);
        Assert.Equal("db-gateway", call.Client);
        Assert.Equal(path.Replace("/api/firmware/api-boards", "/api/esphome/api-boards"), call.PathAndQuery);
    }

    [Theory]
    [InlineData("PUT", "/api/firmware/api-boards/a0b1c2d3e4f5/seen")]
    [InlineData("PUT", "/api/firmware/api-boards/a0b1c2d3e4f5/status")]
    [InlineData("PUT", "/api/firmware/api-boards/a0b1c2d3e4f5/pending-key")]
    [InlineData("POST", "/api/firmware/api-boards/a0b1c2d3e4f5/pending-key/commit")]
    [InlineData("PUT", "/api/firmware/api-boards/probes/0123456789abcdef/failed")]
    public async Task ConnectivitysRoutes_AreNotProxied(string method, string path)
    {
        await using var host = await GatewayTestHost.StartAsync();

        var response = await host.SendAsync(new HttpMethod(method), path, host.TokenFor("admin"));

        Assert.True(response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed,
            $"{method} {path} → {(int)response.StatusCode}");
        Assert.Empty(host.Upstreams.Calls);
    }
}
