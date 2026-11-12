// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

using System.Security.Cryptography;
using System.Text;

using Domovoy.Contracts.Security;
using Domovoy.DbGateway.Stores;

using MongoDB.Driver;

namespace Domovoy.DbGateway.Endpoints;

/// <summary>
/// Assistant tokens (assistant phase 1): long-lived credentials an MCP client application presents to the
/// house tools. A token acts on behalf of a user or of a guest and can only narrow that principal's rights.
/// The secret is returned once, at creation; the house keeps its SHA-256 hash (the secret is 256 random bits,
/// so a slow password hash buys nothing here). Managed through the api-gateway (policy <c>system.admin</c>);
/// <c>/verify</c> is for the assistant service inside the network.
/// <para><b>Storage seam (Epic 3H):</b> tokens go through <see cref="IAssistantTokenStore"/>; the principal's
/// user and roles are read the way login reads them.</para>
/// </summary>
public static class AssistantTokenEndpoints
{
    /// <summary>Prefix of every secret — recognisable in a config file or a leaked log.</summary>
    public const string SecretPrefix = "dmv_";

    private static readonly TimeSpan TouchEvery = TimeSpan.FromMinutes(1);

    public static void MapAssistantTokenEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/assistant-tokens").WithTags("AssistantTokens").WithOpenApi();

        group.MapGet("/", async (IAssistantTokenStore store, CancellationToken ct) =>
            Results.Ok(await store.ListAsync(ct)));

        group.MapGet("/{id}", async (string id, IAssistantTokenStore store, CancellationToken ct) =>
            await store.GetAsync(id, ct) is { } token ? Results.Ok(token) : Results.NotFound());

        group.MapPost("/", async (
            AssistantTokenCreateRequest request, IAssistantTokenStore store, IMongoDatabase db, CancellationToken ct) =>
        {
            var name = request.Name?.Trim();
            if (string.IsNullOrEmpty(name) || name.Length > 80)
                return Results.BadRequest(new { error = "Имя токена обязательно (до 80 символов)." });

            var actsAs = string.IsNullOrWhiteSpace(request.ActsAs) ? AssistantTokenPrincipals.Guest : request.ActsAs.Trim();
            var isGuest = string.Equals(actsAs, AssistantTokenPrincipals.Guest, StringComparison.OrdinalIgnoreCase);
            var maxRisk = string.IsNullOrWhiteSpace(request.MaxRisk) ? RiskClasses.Confirm : request.MaxRisk.Trim().ToLowerInvariant();
            if (!RiskClasses.IsGrantable(maxRisk))
                return Results.BadRequest(new { error = $"Класс риска: {string.Join(", ", RiskClasses.Grantable)}." });

            if (isGuest)
            {
                actsAs = AssistantTokenPrincipals.Guest;
                // A guest never goes above ordinary things — say so in the record rather than imply more.
                maxRisk = RiskClasses.Free;
            }
            else
            {
                var user = await FindUserAsync(db, actsAs, ct);
                if (user is null || !user.Enabled)
                    return Results.BadRequest(new { error = "Пользователь не найден или отключён." });

                if (maxRisk == RiskClasses.Owner)
                {
                    var permissions = await AuthEndpoints.ResolvePermissionsAsync(db, user.RoleIds);
                    if (!permissions.Contains(WellKnownPermissions.SystemAdmin))
                        return Results.BadRequest(new { error = "Класс «owner» — только для токена от имени хозяина." });
                }
            }

            var secret = SecretPrefix + Base64Url(RandomNumberGenerator.GetBytes(32));
            var token = new AssistantToken
            {
                Id = Guid.NewGuid().ToString("N"),
                Name = name,
                Kind = string.IsNullOrWhiteSpace(request.Kind) ? AssistantTokenKinds.Remote : request.Kind.Trim(),
                ActsAs = actsAs,
                ReadOnly = request.ReadOnly ?? true,
                MaxRisk = maxRisk,
                CreatedBy = string.IsNullOrWhiteSpace(request.CreatedBy) ? null : request.CreatedBy.Trim(),
                CreatedAt = DateTime.UtcNow,
            };

            await store.InsertAsync(token, Hash(secret), ct);
            return Results.Created($"/api/assistant-tokens/{token.Id}", new AssistantTokenCreated(token, secret));
        });

        group.MapDelete("/{id}", async (string id, IAssistantTokenStore store, CancellationToken ct) =>
            await store.RevokeAsync(id, DateTime.UtcNow, ct) ? Results.NoContent() : Results.NotFound());

        group.MapPost("/verify", async (
            AssistantTokenVerifyRequest request, IAssistantTokenStore store, IMongoDatabase db, CancellationToken ct) =>
        {
            var invalid = new AssistantTokenVerifyResult(false);
            if (string.IsNullOrWhiteSpace(request.Secret) || !request.Secret.StartsWith(SecretPrefix, StringComparison.Ordinal))
                return Results.Ok(invalid);

            var token = await store.FindActiveByHashAsync(Hash(request.Secret.Trim()), ct);
            if (token is null) return Results.Ok(invalid);

            AssistantTokenVerifyResult result;
            if (string.Equals(token.ActsAs, AssistantTokenPrincipals.Guest, StringComparison.OrdinalIgnoreCase))
            {
                var roles = new List<string> { "guest" };
                result = new AssistantTokenVerifyResult(
                    true, token, null, null, roles, await AuthEndpoints.ResolvePermissionsAsync(db, roles));
            }
            else
            {
                // The token is only as good as the person it acts for: disable the user and it stops working.
                var user = await FindUserAsync(db, token.ActsAs, ct);
                if (user is null || !user.Enabled) return Results.Ok(invalid);
                result = new AssistantTokenVerifyResult(
                    true, token, user.Id, user.DisplayName, user.RoleIds,
                    await AuthEndpoints.ResolvePermissionsAsync(db, user.RoleIds));
            }

            var now = DateTime.UtcNow;
            if (token.LastUsedAt is null || now - token.LastUsedAt > TouchEvery)
                await store.TouchAsync(token.Id, now, ct);

            return Results.Ok(result);
        });
    }

    public static string Hash(string secret) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(secret))).ToLowerInvariant();

    private static string Base64Url(byte[] bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static async Task<User?> FindUserAsync(IMongoDatabase db, string id, CancellationToken ct) =>
        await db.GetCollection<User>(UsersEndpoints.Collection).Find(u => u.Id == id).FirstOrDefaultAsync(ct);
}
