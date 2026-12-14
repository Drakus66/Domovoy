// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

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

    private readonly UserInfoClient _users;
    private readonly ILogger<BuilderAccess> _logger;
    private readonly TtlCache<bool> _cache;

    public BuilderAccess(UserInfoClient users, ILogger<BuilderAccess> logger, TimeProvider? clock = null)
    {
        _users = users;
        _logger = logger;
        _cache = new TtlCache<bool>(CacheFor, clock);
    }

    /// <summary>Право из учётной записи: сборщик пишет и прошивает код в дом — только хозяину.</summary>
    public static bool Allows(AuthUserInfo user) => user.Permissions.Contains(WellKnownPermissions.SystemAdmin);

    /// <summary>
    /// Пускать ли <paramref name="userId"/>. Недоступный DbGateway — «нет»: при сомнении сборщик закрыт, и
    /// такой ответ не кешируется, чтобы восстановившийся бэкенд пустил сразу.
    /// </summary>
    public async Task<bool> IsAllowedAsync(string userId, CancellationToken ct)
    {
        if (_cache.TryGet(userId, out var allowed)) return allowed;

        var lookup = await _users.LookupAsync(userId, ct);
        if (lookup.Status == UserLookupStatus.Unavailable)
        {
            _logger.LogWarning("Сборщик ESPHome: не удалось проверить пользователя {UserId} — вход закрыт", userId);
            return false;
        }

        allowed = lookup.User is not null && Allows(lookup.User);
        _cache.Set(userId, allowed);
        return allowed;
    }

    /// <summary>Забыть ответ по пользователю (выход из Домового).</summary>
    public void Forget(string userId) => _cache.Remove(userId);
}
