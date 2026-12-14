// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

using Domovoy.Contracts.Home;

namespace Domovoy.ApiGateway.Services;

/// <summary>How an OwnTracks report's token checked out.</summary>
public enum PresenceTokenCheck
{
    /// <summary>The token matches, or none is configured (the endpoint is open by the owner's choice).</summary>
    Accepted = 0,

    /// <summary>A token is configured and the report did not carry it.</summary>
    Rejected = 1,

    /// <summary>The settings were never read, so it is not known whether a token is required — refuse (503).</summary>
    Unknown = 2,
}

/// <summary>
/// The OwnTracks ingest token from the presence settings (roadmap Epic 3D), checked <b>fail-closed</b>. The anonymous
/// presence endpoint used to read the settings on every POST and, when the DbGateway did not answer, took the endpoint
/// as open — a stranger could spoof who is home during any hiccup. Now the settings are remembered for
/// <see cref="CacheFor"/>; when a refresh fails, the last known settings still decide (a token that was set is still
/// required), and when nothing was ever read the answer is <see cref="PresenceTokenCheck.Unknown"/>.
/// </summary>
public sealed class PresenceIngestToken
{
    public static readonly TimeSpan CacheFor = TimeSpan.FromSeconds(30);

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ILogger<PresenceIngestToken> _logger;
    private readonly TimeProvider _clock;
    private readonly SemaphoreSlim _gate = new(1, 1);
    // A reference, swapped whole: read without the lock on the fast path, so it must never be seen half-written.
    private volatile KnownSettings? _known;

    public PresenceIngestToken(IHttpClientFactory httpClientFactory, ILogger<PresenceIngestToken> logger, TimeProvider? clock = null)
    {
        _httpClientFactory = httpClientFactory;
        _logger = logger;
        _clock = clock ?? TimeProvider.System;
    }

    /// <summary>Check the token a report <paramref name="supplied"/> (null — none).</summary>
    public async Task<PresenceTokenCheck> CheckAsync(string? supplied, CancellationToken ct)
    {
        var settings = await GetAsync(ct);
        if (settings is null) return PresenceTokenCheck.Unknown;
        if (string.IsNullOrEmpty(settings.Token)) return PresenceTokenCheck.Accepted;

        // Constant time: the comparison must not tell a guesser how many leading characters were right.
        var expected = Encoding.UTF8.GetBytes(settings.Token);
        var actual = Encoding.UTF8.GetBytes(supplied ?? string.Empty);
        return CryptographicOperations.FixedTimeEquals(expected, actual) ? PresenceTokenCheck.Accepted : PresenceTokenCheck.Rejected;
    }

    /// <summary>The settings changed (saved through the gateway): read them again on the next report.</summary>
    public void Invalidate()
    {
        if (_known is { } known) _known = known with { At = DateTimeOffset.MinValue };
    }

    private async Task<KnownSettings?> GetAsync(CancellationToken ct)
    {
        var fresh = _known;
        if (fresh is not null && _clock.GetUtcNow() - fresh.At < CacheFor) return fresh;

        await _gate.WaitAsync(ct);
        try
        {
            var again = _known;
            if (again is not null && _clock.GetUtcNow() - again.At < CacheFor) return again;

            try
            {
                var client = _httpClientFactory.CreateClient("db-gateway");
                var settings = await client.GetFromJsonAsync<PresenceSettings>("api/settings/presence", Json, ct);
                var token = string.IsNullOrWhiteSpace(settings?.OwnTracksToken) ? null : settings!.OwnTracksToken;
                _known = new KnownSettings(token, _clock.GetUtcNow());
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                // Keep what was known: a token that was required stays required while the settings are unreadable.
                _logger.LogWarning("Presence ingest token not refreshed ({Error}); {Fallback}", ex.Message,
                    _known is null ? "refusing reports until the settings are readable" : "using the last known settings");
            }

            return _known;
        }
        finally
        {
            _gate.Release();
        }
    }

    private sealed record KnownSettings(string? Token, DateTimeOffset At);
}
