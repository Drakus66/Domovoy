// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;

using Domovoy.Contracts.Plugins;

using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.Extensions.Options;

namespace Domovoy.ApiGateway.Services;

/// <summary>
/// Who a plugin token belongs to (plan «учётки плагинов» Ф2): asks the supervisor, which issued it, and remembers the
/// answer for <see cref="CacheFor"/> — the gateway is asked on every request of the plugin, and a stopped plugin's
/// token must stop working within seconds, not live as long as the plugin did. An unreachable supervisor means
/// "no" and is not remembered.
/// </summary>
public sealed class PluginTokenIntrospector
{
    public static readonly TimeSpan CacheFor = TimeSpan.FromSeconds(30);

    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ILogger<PluginTokenIntrospector> _logger;
    private readonly TimeProvider _clock;
    private readonly ConcurrentDictionary<string, (PluginTokenIdentity Identity, DateTimeOffset At)> _cache = new(StringComparer.Ordinal);

    public PluginTokenIntrospector(IHttpClientFactory httpClientFactory, ILogger<PluginTokenIntrospector> logger, TimeProvider? clock = null)
    {
        _httpClientFactory = httpClientFactory;
        _logger = logger;
        _clock = clock ?? TimeProvider.System;
    }

    public async Task<PluginTokenIdentity?> IntrospectAsync(string token, CancellationToken ct)
    {
        var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token)));
        var now = _clock.GetUtcNow();
        if (_cache.TryGetValue(key, out var hit) && now - hit.At < CacheFor) return hit.Identity;

        PluginTokenIdentity? identity;
        try
        {
            var client = _httpClientFactory.CreateClient("plugin-supervisor");
            using var response = await client.PostAsJsonAsync("internal/plugin-tokens/introspect", new { token }, ct);
            if (response.StatusCode == HttpStatusCode.NotFound) identity = null;
            else
            {
                response.EnsureSuccessStatusCode();
                identity = await response.Content.ReadFromJsonAsync<PluginTokenIdentity>(cancellationToken: ct);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            _logger.LogWarning("Токен плагина не проверен — супервизор недоступен: {Error}", ex.Message);
            return null;
        }

        // Only a "yes" is kept: the key is whatever an anonymous request sends, so remembering every "no" would let a
        // stream of made-up tokens grow the cache without end. Expired entries go when the cache grows.
        if (identity is null) _cache.TryRemove(key, out _);
        else
        {
            if (_cache.Count >= PruneAbove)
                foreach (var (stale, entry) in _cache)
                    if (now - entry.At >= CacheFor) _cache.TryRemove(stale, out _);
            _cache[key] = (identity, now);
        }
        return identity;
    }

    private const int PruneAbove = 256;
}

/// <summary>The supervisor's answer about a token.</summary>
public sealed record PluginTokenIdentity(string PluginId, IReadOnlyList<string> Scopes);

/// <summary>
/// The <c>Authorization: Plugin &lt;token&gt;</c> scheme. Evaluated only on endpoints whose policy names it
/// (<see cref="PluginScopePolicies"/>) — the fallback policy and the permission policies authenticate with JWT only,
/// so a plugin token opens nothing else in the gateway.
/// </summary>
public sealed class PluginTokenAuthenticationHandler(
    IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder,
    PluginTokenIntrospector introspector)
    : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    public const string SchemeName = "PluginToken";
    public const string HeaderScheme = "Plugin";
    public const string PluginClaim = "plugin";
    public const string ScopeClaim = "plugin_scope";

    protected override async Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        var header = Request.Headers.Authorization.ToString();
        if (!header.StartsWith(HeaderScheme + " ", StringComparison.OrdinalIgnoreCase)) return AuthenticateResult.NoResult();

        var token = header[(HeaderScheme.Length + 1)..].Trim();
        if (token.Length == 0) return AuthenticateResult.Fail("empty plugin token");

        var identity = await introspector.IntrospectAsync(token, Context.RequestAborted);
        if (identity is null) return AuthenticateResult.Fail("unknown plugin token");

        var claims = new List<Claim> { new(PluginClaim, identity.PluginId), new(ClaimTypes.Name, "plugin:" + identity.PluginId) };
        claims.AddRange(identity.Scopes.Select(s => new Claim(ScopeClaim, s)));
        var principal = new ClaimsPrincipal(new ClaimsIdentity(claims, SchemeName));
        return AuthenticateResult.Success(new AuthenticationTicket(principal, SchemeName));
    }
}

/// <summary>An endpoint a plugin may reach with <see cref="Scope"/> — and that a signed-in person reaches as before.</summary>
public sealed class PluginScopeRequirement(string scope) : IAuthorizationRequirement
{
    public string Scope { get; } = scope;
}

/// <summary>
/// Grants <see cref="PluginScopeRequirement"/> to a plugin holding the scope, or to any signed-in user (exactly what
/// the fallback policy asked of them before). With enforcement off the API is open, as everywhere.
/// </summary>
public sealed class PluginScopeAuthorizationHandler(AuthEnforcementOptions enforcement) : AuthorizationHandler<PluginScopeRequirement>
{
    protected override Task HandleRequirementAsync(AuthorizationHandlerContext context, PluginScopeRequirement requirement)
    {
        if (!enforcement.Enabled
            || context.User.Identities.Any(i => i.IsAuthenticated && i.AuthenticationType == PluginTokenAuthenticationHandler.SchemeName
                                                && i.HasClaim(PluginTokenAuthenticationHandler.ScopeClaim, requirement.Scope))
            || context.User.Identities.Any(i => i.IsAuthenticated && i.AuthenticationType != PluginTokenAuthenticationHandler.SchemeName))
            context.Succeed(requirement);
        return Task.CompletedTask;
    }
}

/// <summary>Policies of the plugin scopes (<see cref="PluginGatewayScopes"/>), one per scope.</summary>
public static class PluginScopePolicies
{
    public const string Prefix = "plugin-or-user:";

    public const string LocationRead = Prefix + PluginGatewayScopes.SettingsLocationRead;
    public const string Geocode = Prefix + PluginGatewayScopes.Geocode;

    /// <summary>
    /// Registers the policies. With enforcement on they authenticate with both the user's JWT and the plugin token;
    /// off, there is no authentication at all and the handler lets everything through.
    /// </summary>
    public static void AddPluginScopePolicies(this AuthorizationOptions options, bool enforcement)
    {
        foreach (var scope in PluginGatewayScopes.All)
            options.AddPolicy(Prefix + scope, policy =>
            {
                if (enforcement)
                    policy.AddAuthenticationSchemes(JwtBearerDefaults.AuthenticationScheme, PluginTokenAuthenticationHandler.SchemeName);
                policy.AddRequirements(new PluginScopeRequirement(scope));
            });
    }
}
