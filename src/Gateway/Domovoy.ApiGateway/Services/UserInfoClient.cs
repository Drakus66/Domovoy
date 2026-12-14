// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

using System.Net.Http.Json;

using Domovoy.Contracts.Security;

namespace Domovoy.ApiGateway.Services;

/// <summary>What the DbGateway said about a user account.</summary>
public enum UserLookupStatus
{
    /// <summary>The account exists and is enabled.</summary>
    Found = 0,

    /// <summary>No such account, or it is disabled — a verdict.</summary>
    Gone = 1,

    /// <summary>The DbGateway did not answer — not a verdict about the user.</summary>
    Unavailable = 2,
}

public readonly record struct UserLookup(UserLookupStatus Status, AuthUserInfo? User = null);

/// <summary>
/// The live account behind a user id (<c>GET api/auth/user-info/{id}</c> on the DbGateway) — one place for the
/// token refresh and the ESPHome builder pass, which both re-check the account rather than trust an old token.
/// Uncached: each caller decides how long it may remember the answer.
/// </summary>
public sealed class UserInfoClient
{
    private readonly IHttpClientFactory _httpClientFactory;

    public UserInfoClient(IHttpClientFactory httpClientFactory) => _httpClientFactory = httpClientFactory;

    public async Task<UserLookup> LookupAsync(string userId, CancellationToken ct)
    {
        try
        {
            var client = _httpClientFactory.CreateClient("db-gateway");
            using var response = await client.GetAsync($"api/auth/user-info/{Uri.EscapeDataString(userId)}", ct);
            if (!response.IsSuccessStatusCode)
                return new UserLookup((int)response.StatusCode >= 500 ? UserLookupStatus.Unavailable : UserLookupStatus.Gone);

            var user = await response.Content.ReadFromJsonAsync<AuthUserInfo>(cancellationToken: ct);
            return user is null ? new UserLookup(UserLookupStatus.Gone) : new UserLookup(UserLookupStatus.Found, user);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            return new UserLookup(UserLookupStatus.Unavailable);
        }
    }
}
