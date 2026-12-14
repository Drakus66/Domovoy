// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;

using Domovoy.Access;
using Domovoy.AssistantService.Configuration;
using Domovoy.AssistantService.Gateway;
using Domovoy.Contracts.Security;

using Microsoft.Extensions.Options;

namespace Domovoy.AssistantService.Tokens;

/// <summary>
/// Turns a presented token secret into a <see cref="Caller"/>. The house (DbGateway) is the authority; the
/// answer is cached briefly so a conversation does not cost a round-trip per tool call. A revocation
/// therefore bites within <see cref="AssistantOptions.TokenCacheSeconds"/>.
/// </summary>
public sealed class TokenVerifier
{
    private static readonly TimeSpan NegativeTtl = TimeSpan.FromSeconds(5);

    private readonly IHouseApi _api;
    private readonly TimeProvider _time;
    private readonly TimeSpan _ttl;
    private readonly ConcurrentDictionary<string, (Caller? Caller, DateTime Until)> _cache = new(StringComparer.Ordinal);

    public TokenVerifier(IHouseApi api, TimeProvider time, IOptions<AssistantOptions> options)
    {
        _api = api;
        _time = time;
        _ttl = TimeSpan.FromSeconds(Math.Max(1, options.Value.TokenCacheSeconds));
    }

    public async Task<Caller?> VerifyAsync(string secret, string channel, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(secret) || secret.Length > 512) return null;

        // Keyed by a hash: the cache must not become a second place that holds live secrets.
        var key = channel + ":" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(secret)));
        var now = _time.GetUtcNow().UtcDateTime;
        if (_cache.TryGetValue(key, out var hit) && hit.Until > now) return hit.Caller;

        var result = await _api.VerifyTokenAsync(secret, ct);
        var caller = result is { Valid: true, Token: not null } ? FromToken(result, channel) : null;

        // An unreachable gateway is not a verdict on the token — do not cache it as one.
        if (result is not null)
            _cache[key] = (caller, now + (caller is null ? NegativeTtl : _ttl));

        if (_cache.Count > 1000)
            foreach (var stale in _cache.Where(kv => kv.Value.Until <= now).Select(kv => kv.Key).ToList())
                _cache.TryRemove(stale, out _);

        return caller;
    }

    public static Caller FromToken(AssistantTokenVerifyResult result, string channel)
    {
        var token = result.Token!;
        var isGuest = string.Equals(token.ActsAs, AssistantTokenPrincipals.Guest, StringComparison.OrdinalIgnoreCase)
                      || string.IsNullOrEmpty(result.UserId);
        return new Caller
        {
            Channel = channel,
            Principal = isGuest ? PrincipalKind.Guest : PrincipalKind.User,
            UserId = isGuest ? null : result.UserId,
            ActorId = token.Id,
            ActorName = token.Name,
            Roles = result.Roles?.ToArray() ?? Array.Empty<string>(),
            Permissions = result.Permissions?.ToArray() ?? Array.Empty<string>(),
            MaxRisk = isGuest ? RiskClass.Free : RiskPolicy.Parse(token.MaxRisk),
            ReadOnly = token.ReadOnly,
        };
    }
}
