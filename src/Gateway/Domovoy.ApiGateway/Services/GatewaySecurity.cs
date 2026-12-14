// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

using System.Net;
using System.Text;

using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.IdentityModel.Tokens;

using IPNetwork = Microsoft.AspNetCore.HttpOverrides.IPNetwork;

namespace Domovoy.ApiGateway.Services;

/// <summary>
/// Authentication and authorization of the gateway in one place — what <see cref="Program"/> registers and what the
/// gateway's own tests stand up, so a test of "who may call what" exercises the real policies, not a copy of them.
/// </summary>
public static class GatewaySecurity
{
    /// <summary>
    /// Register the JWT scheme (when <c>JwtSettings:Enabled</c>), the plugin-token scheme, one policy per permission,
    /// the plugin-scope policies and — with enforcement on — the fallback "signed-in person" policy. Returns whether
    /// enforcement is on.
    /// </summary>
    public static bool AddGatewaySecurity(this IServiceCollection services, IConfiguration configuration)
    {
        // Local auth (mobile-app / remote-access track). JWT is gated behind JwtSettings:Enabled: OFF in dev /
        // integration tests (the API stays open, exactly as before), ON in the compose/production posture that
        // gets exposed externally. AuthController mints the tokens; the DbGateway verifies credentials.
        var jwtSettings = configuration.GetSection("JwtSettings");
        var jwtEnabled = jwtSettings.GetValue<bool>("Enabled");
        services.AddSingleton(new AuthEnforcementOptions { Enabled = jwtEnabled });
        services.AddSingleton<JwtTokenService>();
        services.AddSingleton<IAuthorizationHandler, PermissionAuthorizationHandler>();
        // Plugin tokens (plan «учётки плагинов» Ф2): issued by the supervisor, checked with it, open only the
        // endpoints that name a plugin scope.
        services.AddSingleton<PluginTokenIntrospector>();
        services.AddSingleton<IAuthorizationHandler, PluginScopeAuthorizationHandler>();

        if (jwtEnabled)
        {
            // Падает на старте, а не на первом входе: неверная настройка безопасности должна быть
            // видна сразу и в журнале, а не проявляться подписью общеизвестным секретом.
            var secretKey = JwtTokenService.RequireSecret(configuration);
            var issuer = jwtSettings["Issuer"] ?? "domovoy";
            var audience = jwtSettings["Audience"] ?? "domovoy-clients";

            services.AddAuthentication(options =>
            {
                options.DefaultAuthenticateScheme = JwtBearerDefaults.AuthenticationScheme;
                options.DefaultChallengeScheme = JwtBearerDefaults.AuthenticationScheme;
            })
            .AddScheme<Microsoft.AspNetCore.Authentication.AuthenticationSchemeOptions, PluginTokenAuthenticationHandler>(
                PluginTokenAuthenticationHandler.SchemeName, _ => { })
            .AddJwtBearer(options =>
            {
                // Short claim names are used verbatim (JwtTokenService writes sub/uname/role/perm).
                options.MapInboundClaims = false;
                options.TokenValidationParameters = new TokenValidationParameters
                {
                    ValidateIssuer = true,
                    ValidateAudience = true,
                    ValidateLifetime = true,
                    ValidateIssuerSigningKey = true,
                    ValidIssuer = issuer,
                    ValidAudience = audience,
                    IssuerSigningKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(secretKey)),
                    NameClaimType = JwtTokenService.NameClaim,
                    RoleClaimType = JwtTokenService.RoleClaim,
                    ClockSkew = TimeSpan.FromSeconds(30),
                };

                // SignalR can't set an Authorization header on the WebSocket; the JS client passes the token as
                // the access_token query arg on /hub/*. Lift it into the request for those paths only, and never
                // let it reach the request log (RequestLoggingMiddleware redacts it).
                options.Events = new JwtBearerEvents
                {
                    OnMessageReceived = context =>
                    {
                        var accessToken = context.Request.Query["access_token"];
                        var path = context.HttpContext.Request.Path;
                        if (!string.IsNullOrEmpty(accessToken) && path.StartsWithSegments("/hub"))
                            context.Token = accessToken;
                        return Task.CompletedTask;
                    }
                };
            });
        }

        services.AddAuthorization(options =>
        {
            // One policy per permission (named as the permission string) for [Authorize(Policy = ...)].
            options.AddPermissionPolicies();
            options.AddPluginScopePolicies(jwtEnabled);

            // When enforcement is on, every endpoint requires an authenticated user unless it opts out with
            // [AllowAnonymous] (login/refresh) — that's the blanket gate that closes the whole API. Off in dev.
            if (jwtEnabled)
                // A person's JWT only: a plugin token authenticates nowhere but on its scopes' endpoints.
                options.FallbackPolicy = new AuthorizationPolicyBuilder(JwtBearerDefaults.AuthenticationScheme)
                    .RequireAuthenticatedUser()
                    .Build();
        });

        return jwtEnabled;
    }

    /// <summary>
    /// Trust <c>X-Forwarded-For</c>/<c>-Proto</c> from the reverse proxy in front of the gateway (nginx of the WebUI),
    /// so <c>RemoteIpAddress</c> is the browser's address, not nginx's — the login throttle is keyed by it, and with
    /// every request coming "from nginx" a stranger's wrong passwords locked the owner out.
    ///
    /// <para>Trusted senders: <c>ForwardedHeaders:KnownNetworks</c> (CIDR list) and <c>ForwardedHeaders:KnownProxies</c>
    /// (addresses). Default — loopback and <c>172.16.0.0/12</c>, the pool Docker assigns its bridge networks from
    /// (domovoy-network has no fixed subnet). A request from anywhere else keeps its own address whatever header it
    /// sends. Only the last hop is taken (<c>ForwardLimit = 1</c>): nginx appends the address it saw, so what a client
    /// wrote into the header itself is ignored.</para>
    /// </summary>
    public static IServiceCollection AddGatewayForwardedHeaders(this IServiceCollection services, IConfiguration configuration)
    {
        var section = configuration.GetSection("ForwardedHeaders");
        var networks = section.GetSection("KnownNetworks").Get<string[]>() ?? ["172.16.0.0/12"];
        var proxies = section.GetSection("KnownProxies").Get<string[]>() ?? [];

        services.Configure<ForwardedHeadersOptions>(options =>
        {
            options.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
            options.ForwardLimit = 1;
            // Defaults (loopback) stay; the configured ones are added.
            foreach (var network in networks.Where(n => !string.IsNullOrWhiteSpace(n)))
                options.KnownNetworks.Add(ParseNetwork(network.Trim()));
            foreach (var proxy in proxies.Where(p => !string.IsNullOrWhiteSpace(p)))
                options.KnownProxies.Add(IPAddress.Parse(proxy.Trim()));
        });
        return services;
    }

    /// <summary><c>address/prefix</c> → network; a bare address is a single-host network.</summary>
    public static IPNetwork ParseNetwork(string cidr)
    {
        var slash = cidr.IndexOf('/');
        var address = IPAddress.Parse(slash < 0 ? cidr : cidr[..slash]);
        var prefix = slash < 0
            ? (address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6 ? 128 : 32)
            : int.Parse(cidr[(slash + 1)..], System.Globalization.CultureInfo.InvariantCulture);
        return new IPNetwork(address, prefix);
    }
}
