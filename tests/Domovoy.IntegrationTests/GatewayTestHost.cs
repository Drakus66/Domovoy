// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;

using Domovoy.ApiGateway.Controllers;
using Domovoy.ApiGateway.Services;
using Domovoy.Contracts.Security;
using Domovoy.DbGateway.Services;
using Domovoy.MessageBus;

using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Domovoy.IntegrationTests;

/// <summary>
/// The api-gateway's controllers on a real Kestrel (loopback, a free port) with the gateway's own security
/// registration (<see cref="GatewaySecurity"/>) — the same policies Program wires — and the upstream services and the
/// bus replaced by fakes. Lets a test ask "may a guest / resident / kiosk / owner call this" over HTTP.
/// </summary>
internal sealed class GatewayTestHost : IAsyncDisposable
{
    public const string Secret = "unit-test-secret-key-that-is-plenty-long-enough-1234567890";

    private readonly WebApplication _app;

    private GatewayTestHost(WebApplication app, FakeUpstreams upstreams, GatewayRecordingBus bus, Uri address)
    {
        _app = app;
        Upstreams = upstreams;
        Bus = bus;
        Http = new HttpClient { BaseAddress = address };
    }

    public FakeUpstreams Upstreams { get; }
    public GatewayRecordingBus Bus { get; }
    public HttpClient Http { get; }

    public JwtTokenService Jwt => _app.Services.GetRequiredService<JwtTokenService>();

    public static async Task<GatewayTestHost> StartAsync(bool enforce = true, Action<FakeUpstreams>? setup = null)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Production" });
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["JwtSettings:Enabled"] = enforce ? "true" : "false",
            ["JwtSettings:SecretKey"] = Secret,
            ["JwtSettings:Issuer"] = "domovoy",
            ["JwtSettings:Audience"] = "domovoy-clients",
        });

        var upstreams = new FakeUpstreams();
        setup?.Invoke(upstreams);
        var bus = new GatewayRecordingBus();

        builder.Services.AddControllers().AddApplicationPart(typeof(ProxyController).Assembly);
        builder.Services.AddGatewaySecurity(builder.Configuration);
        builder.Services.AddGatewayForwardedHeaders(builder.Configuration);
        builder.Services.AddProblemDetails();
        builder.Services.AddSingleton<IHttpClientFactory>(upstreams);
        builder.Services.AddSingleton<IMessageBus>(bus);
        builder.Services.AddSingleton<UserInfoClient>();
        builder.Services.AddSingleton<BuilderAccess>();
        builder.Services.AddSingleton<LoginThrottle>();
        builder.Services.AddSingleton<DeviceAccessGuard>();
        builder.Services.AddSingleton<PresenceIngestToken>();
        builder.Services.AddSingleton<ZigbeeBridgeStateCache>();
        // ZigbeeController also takes the coordinator launcher (topology 13); the monitor is not hosted here,
        // so nothing polls the launcher — the adapter state stays "unavailable".
        builder.Services.AddSignalR();
        builder.Services.AddSingleton<ZigbeeLauncherClient>();
        builder.Services.AddSingleton<ZigbeeAdapterMonitor>();

        var app = builder.Build();
        app.UseForwardedHeaders();
        app.UseExceptionHandler();
        if (enforce) app.UseAuthentication();
        app.UseAuthorization();
        app.MapControllers();
        await app.StartAsync();

        return new GatewayTestHost(app, upstreams, bus, new Uri(app.Urls.First()));
    }

    /// <summary>A signed-in user holding the built-in role <paramref name="roleId"/> (SecuritySeeder).</summary>
    public string TokenFor(string roleId, string userId = "u1")
    {
        var role = SecuritySeeder.BuiltInRoles.Single(r => r.Id == roleId);
        var user = new AuthUserInfo(userId, roleId + "-user", roleId, null, [roleId], role.Permissions.ToList());
        return Jwt.CreateAccessToken(user).Token;
    }

    public async Task<HttpResponseMessage> SendAsync(HttpMethod method, string path, string? token, object? body = null)
    {
        using var request = new HttpRequestMessage(method, path);
        if (token is not null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        if (body is not null) request.Content = JsonContent.Create(body);
        else if (method != HttpMethod.Get && method != HttpMethod.Delete) request.Content = JsonContent.Create(new { });
        return await Http.SendAsync(request);
    }

    public async ValueTask DisposeAsync()
    {
        Http.Dispose();
        await _app.StopAsync();
        await _app.DisposeAsync();
    }
}

/// <summary>
/// The services behind the gateway. Each named client is answered by <see cref="Respond"/>; by default every request
/// gets <c>200 {}</c>. Records which client and path every request went to.
/// </summary>
internal sealed class FakeUpstreams : IHttpClientFactory
{
    public ConcurrentQueue<(string Client, HttpMethod Method, string PathAndQuery)> Calls { get; } = new();

    /// <summary>(client name, request) → response. Throw to simulate an unreachable service.</summary>
    public Func<string, HttpRequestMessage, HttpResponseMessage> Respond { get; set; } =
        (_, _) => Json(HttpStatusCode.OK, new { });

    public HttpClient CreateClient(string name) =>
        new(new Handler(this, name), disposeHandler: true) { BaseAddress = new Uri($"http://{name}:8080/") };

    public static HttpResponseMessage Json(HttpStatusCode status, object body) =>
        new(status) { Content = JsonContent.Create(body) };

    private sealed class Handler(FakeUpstreams owner, string name) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            owner.Calls.Enqueue((name, request.Method, request.RequestUri!.PathAndQuery));
            return Task.FromResult(owner.Respond(name, request));
        }
    }
}

/// <summary>A bus that only remembers what was published.</summary>
internal sealed class GatewayRecordingBus : IMessageBus
{
    public ConcurrentQueue<(string Exchange, string RoutingKey, object? Message)> Published { get; } = new();

    public Task PublishAsync<T>(string exchange, string routingKey, T message, CancellationToken cancellationToken = default)
    {
        Published.Enqueue((exchange, routingKey, message));
        return Task.CompletedTask;
    }

    public Task SubscribeAsync<T>(string queue, string exchange, string routingKey, Func<T, Task> handler, CancellationToken cancellationToken = default)
        => Task.CompletedTask;

    public Task UnsubscribeAsync(string queue, CancellationToken cancellationToken = default) => Task.CompletedTask;

    public void Dispose() { }
}
