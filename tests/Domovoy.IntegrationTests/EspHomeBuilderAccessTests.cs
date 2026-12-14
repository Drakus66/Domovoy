// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

using System.Net;
using System.Net.Http.Json;

using Domovoy.ApiGateway.Services;
using Domovoy.Contracts.Security;

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

using Xunit;

namespace Domovoy.IntegrationTests;

/// <summary>
/// Вход в сборщик ESPHome через Домового: пропуск в куке годен только как пропуск (и никакой другой токен не
/// годен вместо него), а право — <c>system.admin</c> по живой учётной записи, с коротким кешем.
/// </summary>
public sealed class EspHomeBuilderAccessTests
{
    private const string Secret = "unit-test-secret-key-that-is-plenty-long-enough-1234567890";

    private static JwtTokenService Jwt(string secret = Secret) =>
        new(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["JwtSettings:SecretKey"] = secret,
            ["JwtSettings:Issuer"] = "domovoy",
            ["JwtSettings:Audience"] = "domovoy-clients",
        }).Build());

    private static AuthUserInfo User(params string[] permissions) =>
        new("u1", "owner", "Хозяин", null, new List<string> { "admin" }, permissions.ToList());

    [Fact]
    public void Pass_RoundTripsToItsUser()
    {
        var (token, expires) = Jwt().CreateBuilderToken("u1", TimeSpan.FromHours(12));
        Assert.Equal("u1", Jwt().ValidateBuilderToken(token));
        Assert.InRange(expires, DateTime.UtcNow.AddHours(11.9), DateTime.UtcNow.AddHours(12.1));
    }

    [Fact]
    public void Pass_IsNotInterchangeableWithOtherTokens()
    {
        var jwt = Jwt();
        var (access, _) = jwt.CreateAccessToken(User(WellKnownPermissions.SystemAdmin));
        var refresh = jwt.CreateRefreshToken("u1");
        var (pass, _) = jwt.CreateBuilderToken("u1", TimeSpan.FromHours(1));

        Assert.Null(jwt.ValidateBuilderToken(access));
        Assert.Null(jwt.ValidateBuilderToken(refresh));
        Assert.Null(jwt.ValidateRefreshToken(pass));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("not-a-jwt")]
    public void Pass_GarbageRejected(string? token) => Assert.Null(Jwt().ValidateBuilderToken(token));

    [Fact]
    public void Pass_ForeignKeyRejected()
    {
        var (foreign, _) = Jwt("another-secret-key-that-is-also-long-enough-0987654321").CreateBuilderToken("u1", TimeSpan.FromHours(1));
        Assert.Null(Jwt().ValidateBuilderToken(foreign));
    }

    [Fact]
    public void OnlyOwnerAllowed()
    {
        Assert.True(BuilderAccess.Allows(User(WellKnownPermissions.SystemAdmin)));
        Assert.False(BuilderAccess.Allows(User(WellKnownPermissions.DevicesControl, WellKnownPermissions.PluginsManage)));
    }

    [Fact]
    public async Task LiveAccount_CheckedAndCachedBriefly()
    {
        var clock = new ManualClock(DateTimeOffset.UtcNow);
        var handler = new StubDbGateway(User(WellKnownPermissions.SystemAdmin));
        var access = new BuilderAccess(new UserInfoClient(new Factory(handler)), NullLogger<BuilderAccess>.Instance, clock);

        Assert.True(await access.IsAllowedAsync("u1", default));

        // Роль сняли: в пределах кеша — прежний ответ, по его истечении — закрыто.
        handler.User = User(WellKnownPermissions.DevicesControl);
        Assert.True(await access.IsAllowedAsync("u1", default));
        clock.Advance(BuilderAccess.CacheFor + TimeSpan.FromSeconds(1));
        Assert.False(await access.IsAllowedAsync("u1", default));

        // Пользователь удалён или отключён (DbGateway — 404).
        handler.User = null;
        access.Forget("u1");
        Assert.False(await access.IsAllowedAsync("u1", default));
        Assert.Equal(3, handler.Calls);
    }

    [Fact]
    public async Task BackendDown_Closed_AndNotCached()
    {
        var handler = new StubDbGateway(User(WellKnownPermissions.SystemAdmin)) { Fail = true };
        var access = new BuilderAccess(new UserInfoClient(new Factory(handler)), NullLogger<BuilderAccess>.Instance);

        Assert.False(await access.IsAllowedAsync("u1", default));
        handler.Fail = false;
        Assert.True(await access.IsAllowedAsync("u1", default));
    }

    private sealed class ManualClock(DateTimeOffset now) : TimeProvider
    {
        private DateTimeOffset _now = now;
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan by) => _now += by;
    }

    private sealed class StubDbGateway(AuthUserInfo? user) : HttpMessageHandler
    {
        public AuthUserInfo? User { get; set; } = user;
        public bool Fail { get; set; }
        public int Calls { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Calls++;
            if (Fail) throw new HttpRequestException("db-gateway down");
            Assert.Equal("/api/auth/user-info/u1", request.RequestUri!.AbsolutePath);
            return Task.FromResult(User is null
                ? new HttpResponseMessage(HttpStatusCode.NotFound)
                : new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(User) });
        }
    }

    private sealed class Factory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false)
        {
            BaseAddress = new Uri("http://db-gateway:8080/"),
        };
    }
}
