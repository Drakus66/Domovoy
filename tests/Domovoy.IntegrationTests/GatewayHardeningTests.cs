// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

using System.Net;
using System.Net.Http.Json;
using System.Text.Json;

using Domovoy.ApiGateway.Controllers;
using Domovoy.ApiGateway.Middleware;
using Domovoy.ApiGateway.Services;

using Microsoft.Extensions.Logging.Abstractions;

using Xunit;

namespace Domovoy.IntegrationTests;

/// <summary>
/// The api-gateway's edges (review 2026-12): secrets kept out of the request log, the OwnTracks token checked
/// fail-closed, the login throttle keyed by the real client and counted atomically, upstream failures answered as
/// 502/504, upstream response headers relayed, the long backup operations off the 10-second client.
/// </summary>
public sealed class GatewayHardeningTests
{
    // ---------------------------------------------------------------- request log

    [Theory]
    [InlineData("?access_token=eyJhbGci.x.y", "?access_token=***")]
    [InlineData("?user=anna&key=s3cret", "?user=anna&key=***")]
    [InlineData("?token=a&refresh_token=b&api_key=c&client_secret=d&password=e", "?token=***&refresh_token=***&api_key=***&client_secret=***&password=***")]
    [InlineData("?zoneId=kitchen&limit=10", "?zoneId=kitchen&limit=10")]
    [InlineData("?KEY=x", "?KEY=***")]
    [InlineData("", "")]
    public void RequestLog_RedactsEverySecretParameter(string query, string expected) =>
        Assert.Equal(expected, RequestLoggingMiddleware.Redact(query));

    [Theory]
    [InlineData(200, 50, Microsoft.Extensions.Logging.LogLevel.Debug)]
    [InlineData(404, 50, Microsoft.Extensions.Logging.LogLevel.Debug)]
    [InlineData(200, 5000, Microsoft.Extensions.Logging.LogLevel.Information)]
    [InlineData(502, 50, Microsoft.Extensions.Logging.LogLevel.Warning)]
    public void RequestLog_OrdinaryRequestsStayOutOfTheJournal(int status, int ms, Microsoft.Extensions.Logging.LogLevel level) =>
        Assert.Equal(level, RequestLoggingMiddleware.CompletionLevel(status, TimeSpan.FromMilliseconds(ms)));

    // ---------------------------------------------------------------- OwnTracks token

    private static PresenceIngestToken Token(FakeUpstreams upstreams, ManualClock? clock = null) =>
        new(upstreams, NullLogger<PresenceIngestToken>.Instance, clock);

    [Fact]
    public async Task PresenceToken_NeverRead_IsUnknown()
    {
        var upstreams = new FakeUpstreams { Respond = (_, _) => throw new HttpRequestException("db-gateway down") };
        Assert.Equal(PresenceTokenCheck.Unknown, await Token(upstreams).CheckAsync("anything", default));
    }

    [Fact]
    public async Task PresenceToken_StaysRequiredWhileTheSettingsAreUnreadable()
    {
        var down = false;
        var upstreams = new FakeUpstreams
        {
            Respond = (_, _) => down
                ? throw new HttpRequestException("db-gateway down")
                : FakeUpstreams.Json(HttpStatusCode.OK, new { ownTracksToken = "s3cret" }),
        };
        var clock = new ManualClock(DateTimeOffset.UtcNow);
        var token = Token(upstreams, clock);

        Assert.Equal(PresenceTokenCheck.Accepted, await token.CheckAsync("s3cret", default));
        Assert.Equal(PresenceTokenCheck.Rejected, await token.CheckAsync("guess", default));
        Assert.Equal(PresenceTokenCheck.Rejected, await token.CheckAsync(null, default));
        Assert.Single(upstreams.Calls); // cached, not read per report

        down = true;
        clock.Advance(PresenceIngestToken.CacheFor + TimeSpan.FromSeconds(1));
        Assert.Equal(PresenceTokenCheck.Rejected, await token.CheckAsync(null, default));
        Assert.Equal(PresenceTokenCheck.Accepted, await token.CheckAsync("s3cret", default));
    }

    [Fact]
    public async Task PresenceToken_NoneConfigured_IsOpenByChoice()
    {
        var upstreams = new FakeUpstreams { Respond = (_, _) => FakeUpstreams.Json(HttpStatusCode.OK, new { ownTracksToken = (string?)null }) };
        Assert.Equal(PresenceTokenCheck.Accepted, await Token(upstreams).CheckAsync(null, default));
    }

    [Fact]
    public async Task OwnTracks_RefusesWhenTheSettingsWereNeverRead()
    {
        await using var host = await GatewayTestHost.StartAsync(setup: u => u.Respond = (_, _) => throw new HttpRequestException("down"));
        var response = await host.Http.PostAsJsonAsync("/api/presence/owntracks?user=anna", new { _type = "location", lat = 1.0, lon = 2.0 });
        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Empty(host.Bus.Published);
    }

    [Fact]
    public async Task OwnTracks_ChecksTheConfiguredToken()
    {
        await using var host = await GatewayTestHost.StartAsync(setup: u => u.Respond = (_, _) =>
            FakeUpstreams.Json(HttpStatusCode.OK, new { ownTracksToken = "s3cret" }));
        var report = new { _type = "location", lat = 1.0, lon = 2.0 };

        Assert.Equal(HttpStatusCode.Unauthorized, (await host.Http.PostAsJsonAsync("/api/presence/owntracks?user=anna&key=nope", report)).StatusCode);
        Assert.Empty(host.Bus.Published);
        Assert.Equal(HttpStatusCode.OK, (await host.Http.PostAsJsonAsync("/api/presence/owntracks?user=anna&key=s3cret", report)).StatusCode);
        Assert.Single(host.Bus.Published);
    }

    // ---------------------------------------------------------------- login throttle

    [Fact]
    public async Task Throttle_ParallelGuessesCannotOutrunTheLimit()
    {
        var throttle = new LoginThrottle();
        var key = LoginThrottle.Key("Admin ", "203.0.113.7");

        var admitted = 0;
        await Task.WhenAll(Enumerable.Range(0, 50).Select(i => Task.Run(() =>
        {
            if (throttle.TryBegin(key, out _)) Interlocked.Increment(ref admitted);
        })));

        Assert.Equal(LoginThrottle.MaxFailures, admitted);
    }

    [Fact]
    public void Throttle_WindowExpires_SuccessClears_UnjudgedIsRefunded()
    {
        var clock = new ManualClock(DateTimeOffset.UtcNow);
        var throttle = new LoginThrottle(clock);
        var key = LoginThrottle.Key("admin", "203.0.113.7");

        for (var i = 0; i < LoginThrottle.MaxFailures; i++) Assert.True(throttle.TryBegin(key, out _));
        Assert.False(throttle.TryBegin(key, out var retryAfter));
        Assert.True(retryAfter > TimeSpan.Zero);

        clock.Advance(LoginThrottle.Window + TimeSpan.FromSeconds(1));
        Assert.True(throttle.TryBegin(key, out _));

        throttle.Succeeded(key);
        for (var i = 0; i < LoginThrottle.MaxFailures - 1; i++) Assert.True(throttle.TryBegin(key, out _));
        throttle.Refund(key); // the backend was down: this one does not count
        Assert.True(throttle.TryBegin(key, out _)); // 4th
        Assert.True(throttle.TryBegin(key, out _)); // 5th
        Assert.False(throttle.TryBegin(key, out _));
    }

    [Fact]
    public void Throttle_IsBounded()
    {
        var throttle = new LoginThrottle();
        for (var i = 0; i < LoginThrottle.MaxEntries + 500; i++) throttle.TryBegin(LoginThrottle.Key("u" + i, "203.0.113.7"), out _);
        Assert.True(throttle.Count <= LoginThrottle.MaxEntries);
    }

    [Fact]
    public async Task Login_ThrottleIsPerRealClient_BehindTheProxy()
    {
        await using var host = await GatewayTestHost.StartAsync(setup: u => u.Respond = (_, _) =>
            FakeUpstreams.Json(HttpStatusCode.OK, new { success = false, user = (object?)null }));

        async Task<HttpStatusCode> Login(string clientAddress)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, "/api/auth/login")
            {
                Content = JsonContent.Create(new { username = "admin", password = "wrong" }),
            };
            request.Headers.Add("X-Forwarded-For", clientAddress);
            return (await host.Http.SendAsync(request)).StatusCode;
        }

        for (var i = 0; i < LoginThrottle.MaxFailures; i++) Assert.Equal(HttpStatusCode.Unauthorized, await Login("203.0.113.66"));
        Assert.Equal(HttpStatusCode.TooManyRequests, await Login("203.0.113.66"));

        // The owner at another address is not locked out by the stranger.
        Assert.Equal(HttpStatusCode.Unauthorized, await Login("198.51.100.10"));
    }

    [Theory]
    [InlineData("172.16.0.0/12", "172.18.0.5", true)]
    [InlineData("172.16.0.0/12", "192.168.1.5", false)]
    [InlineData("10.1.2.3", "10.1.2.3", true)]
    [InlineData("fd00::/8", "fd12::1", true)]
    public void ForwardedHeaders_NetworkParsing(string cidr, string address, bool inside) =>
        Assert.Equal(inside, GatewaySecurity.ParseNetwork(cidr).Contains(IPAddress.Parse(address)));

    // ---------------------------------------------------------------- proxy

    [Fact]
    public async Task Proxy_UnreachableUpstreamIs502_TimeoutIs504()
    {
        var fail = (Exception)new HttpRequestException("connection refused");
        await using var host = await GatewayTestHost.StartAsync(setup: u => u.Respond = (_, _) => throw fail);
        var token = host.TokenFor("admin");

        var unreachable = await host.SendAsync(HttpMethod.Get, "/api/zones", token);
        Assert.Equal(HttpStatusCode.BadGateway, unreachable.StatusCode);
        Assert.Equal("application/problem+json", unreachable.Content.Headers.ContentType?.MediaType);
        Assert.Equal(502, (await unreachable.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("status").GetInt32());

        fail = new TaskCanceledException("timeout", new TimeoutException());
        Assert.Equal(HttpStatusCode.GatewayTimeout, (await host.SendAsync(HttpMethod.Get, "/api/zones", token)).StatusCode);
    }

    [Fact]
    public async Task Proxy_RelaysResponseHeaders_ButNotHopByHop()
    {
        await using var host = await GatewayTestHost.StartAsync(setup: u => u.Respond = (_, _) =>
        {
            var response = FakeUpstreams.Json(HttpStatusCode.Created, new { id = "z1" });
            response.Headers.Location = new Uri("/api/zones/z1", UriKind.Relative);
            response.Headers.ETag = new System.Net.Http.Headers.EntityTagHeaderValue("\"v7\"");
            response.Headers.Add("Retry-After", "5");
            response.Headers.Add("X-Upstream-Hint", "keep");
            response.Headers.Add("Access-Control-Allow-Origin", "*");
            response.Headers.Add("Keep-Alive", "timeout=5");
            return response;
        });

        var created = await host.SendAsync(HttpMethod.Post, "/api/zones", host.TokenFor("admin"));

        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        Assert.Equal("/api/zones/z1", created.Headers.Location?.OriginalString);
        Assert.Equal("\"v7\"", created.Headers.ETag?.Tag);
        Assert.Equal("5", created.Headers.GetValues("Retry-After").Single());
        Assert.Equal("keep", created.Headers.GetValues("X-Upstream-Hint").Single());
        Assert.False(created.Headers.Contains("Access-Control-Allow-Origin"));
        Assert.False(created.Headers.Contains("Keep-Alive"));
        Assert.Equal("z1", (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetString());
    }

    [Theory]
    [InlineData("Connection", false)]
    [InlineData("Transfer-Encoding", false)]
    [InlineData("Upgrade", false)]
    [InlineData("Access-Control-Allow-Credentials", false)]
    [InlineData("Location", true)]
    [InlineData("Content-Disposition", true)]
    public void Proxy_HeaderFilter(string header, bool forwarded) => Assert.Equal(forwarded, ProxyResult.IsForwarded(header));

    // ---------------------------------------------------------------- backup

    [Theory]
    [InlineData("POST", "/api/backup/run", BackupController.LongClient)]
    [InlineData("POST", "/api/backup/b.zip/restore", BackupController.LongClient)]
    [InlineData("POST", "/api/backup/upload", BackupController.LongClient)]
    [InlineData("GET", "/api/backup/b.zip/download", BackupController.LongClient)]
    [InlineData("GET", "/api/backup/settings", "db-gateway")]
    public async Task Backup_LongOperationsUseTheClientWithoutTimeout(string method, string path, string client)
    {
        await using var host = await GatewayTestHost.StartAsync();
        Assert.Equal(HttpStatusCode.OK, (await host.SendAsync(new HttpMethod(method), path, host.TokenFor("admin"))).StatusCode);
        Assert.Equal(client, Assert.Single(host.Upstreams.Calls).Client);
    }

    // ---------------------------------------------------------------- shared pieces

    [Fact]
    public void ZigbeeCache_HandsOutCopies()
    {
        var cache = new ZigbeeBridgeStateCache();
        cache.RegisterDevice(new ZigbeeDeviceCacheEntry { IeeeAddress = "0x1", State = new Dictionary<string, object> { ["on"] = true } });

        var copy = Assert.Single(cache.GetDevices());
        cache.ApplyDeviceState("0x1", new Dictionary<string, object> { ["on"] = false, ["brightness"] = 10 });

        Assert.Single(copy.State); // the reader's copy did not change under it
        Assert.Equal(2, Assert.Single(cache.GetDevices()).State.Count);
    }

    [Fact]
    public async Task UserInfo_TellsAVerdictFromAnOutage()
    {
        AuthUserJson? user = new("u1", "anna", "Анна", null, ["resident"], ["devices.view"]);
        var status = HttpStatusCode.OK;
        var upstreams = new FakeUpstreams
        {
            Respond = (_, request) =>
            {
                Assert.Equal("/api/auth/user-info/u1", request.RequestUri!.AbsolutePath);
                return status == HttpStatusCode.OK ? FakeUpstreams.Json(status, user!) : new HttpResponseMessage(status);
            },
        };
        var users = new UserInfoClient(upstreams);

        Assert.Equal(UserLookupStatus.Found, (await users.LookupAsync("u1", default)).Status);
        status = HttpStatusCode.NotFound;
        Assert.Equal(UserLookupStatus.Gone, (await users.LookupAsync("u1", default)).Status);
        status = HttpStatusCode.BadGateway;
        Assert.Equal(UserLookupStatus.Unavailable, (await users.LookupAsync("u1", default)).Status);
        upstreams.Respond = (_, _) => throw new HttpRequestException("down");
        Assert.Equal(UserLookupStatus.Unavailable, (await users.LookupAsync("u1", default)).Status);
    }

    [Fact]
    public void TtlCache_ForgetsAfterItsTime_AndPrunes()
    {
        var clock = new ManualClock(DateTimeOffset.UtcNow);
        var cache = new TtlCache<int>(TimeSpan.FromSeconds(30), clock, pruneAbove: 4);

        cache.Set("a", 1);
        Assert.True(cache.TryGet("a", out var hit) && hit == 1);
        clock.Advance(TimeSpan.FromSeconds(31));
        Assert.False(cache.TryGet("a", out _));

        for (var i = 0; i < 4; i++) cache.Set("k" + i, i);
        clock.Advance(TimeSpan.FromSeconds(31));
        cache.Set("fresh", 9);
        Assert.Equal(1, cache.Count);
    }

    private sealed record AuthUserJson(string Id, string Username, string DisplayName, string? Email, List<string> RoleIds, List<string> Permissions);

    private sealed class ManualClock(DateTimeOffset now) : TimeProvider
    {
        private DateTimeOffset _now = now;
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan by) => _now += by;
    }
}
