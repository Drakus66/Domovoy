// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

using System.Collections.Concurrent;
using System.Net.Http.Json;

using Domovoy.Contracts.Security;

namespace Domovoy.ApiGateway.Services;

/// <summary>
/// Кто сейчас может войти в сборщик ESPHome (Программа ESP32, вход через Домового). Пропуск в куке несёт
/// только пользователя; право — <see cref="WellKnownPermissions.SystemAdmin"/> (администратор = хозяин) —
/// проверяется по живой учётной записи из DbGateway. Ответ кешируется на <see cref="CacheFor"/>: nginx
/// спрашивает на каждый запрос сборщика, включая статику, а снятая роль или отключённый пользователь
/// должны закрывать сборщик за секунды, а не за срок пропуска.
/// </summary>
public sealed class BuilderAccess
{
    public static readonly TimeSpan CacheFor = TimeSpan.FromSeconds(30);

    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ILogger<BuilderAccess> _logger;
    private readonly TimeProvider _clock;
    private readonly ConcurrentDictionary<string, (bool Allowed, DateTimeOffset At)> _cache = new(StringComparer.Ordinal);

    public BuilderAccess(IHttpClientFactory httpClientFactory, ILogger<BuilderAccess> logger, TimeProvider? clock = null)
    {
        _httpClientFactory = httpClientFactory;
        _logger = logger;
        _clock = clock ?? TimeProvider.System;
    }

    /// <summary>Право из учётной записи: сборщик пишет и прошивает код в дом — только хозяину.</summary>
    public static bool Allows(AuthUserInfo user) => user.Permissions.Contains(WellKnownPermissions.SystemAdmin);

    /// <summary>
    /// Пускать ли <paramref name="userId"/>. Недоступный DbGateway — «нет»: при сомнении сборщик закрыт, и
    /// такой ответ не кешируется, чтобы восстановившийся бэкенд пустил сразу.
    /// </summary>
    public async Task<bool> IsAllowedAsync(string userId, CancellationToken ct)
    {
        var now = _clock.GetUtcNow();
        if (_cache.TryGetValue(userId, out var hit) && now - hit.At < CacheFor) return hit.Allowed;

        bool allowed;
        try
        {
            var client = _httpClientFactory.CreateClient("db-gateway");
            using var upstream = await client.GetAsync($"api/auth/user-info/{Uri.EscapeDataString(userId)}", ct);
            if (upstream.IsSuccessStatusCode)
            {
                var user = await upstream.Content.ReadFromJsonAsync<AuthUserInfo>(cancellationToken: ct);
                allowed = user is not null && Allows(user);
            }
            else
            {
                allowed = false;
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "Сборщик ESPHome: не удалось проверить пользователя {UserId} — вход закрыт", userId);
            return false;
        }

        _cache[userId] = (allowed, now);
        return allowed;
    }

    /// <summary>Забыть ответ по пользователю (выход из Домового).</summary>
    public void Forget(string userId) => _cache.TryRemove(userId, out _);
}
