// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

using System.IdentityModel.Tokens.Jwt;

using Domovoy.ApiGateway.Services;
using Domovoy.Contracts.Security;

using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Domovoy.ApiGateway.Controllers;

/// <summary>
/// Вход в сборщик ESPHome через Домового (Программа ESP32). Сборщик не слушает сеть: его отдаёт nginx WebUI
/// на <c>/esphome/</c> из Unix-сокета, спрашивая перед каждым запросом <see cref="Access"/>. Пропуск — HttpOnly-
/// кука с путём <c>/esphome</c> и <c>SameSite=Strict</c>; выдаёт её только <see cref="OpenSession"/>, то есть
/// кнопка в Домовом под учёткой хозяина. Своего пароля у сборщика нет — второй вход не нужен.
/// </summary>
[ApiController]
[Route("api/firmware/builder")]
public class EspHomeBuilderController : ControllerBase
{
    /// <summary>Имя куки-пропуска.</summary>
    public const string CookieName = "domovoy_esphome";

    /// <summary>Путь, на который браузер отдаёт куку: только сборщику, не остальному API.</summary>
    public const string CookiePath = "/esphome";

    /// <summary>
    /// Срок пропуска — рабочая сессия со сборщиком (правка YAML, сборка, прошивка). Длинный срок не
    /// ослабляет вход: право перепроверяется по живой учётной записи на каждом запросе (кеш 30 с).
    /// </summary>
    public static readonly TimeSpan Lifetime = TimeSpan.FromHours(12);

    private readonly JwtTokenService _jwt;
    private readonly BuilderAccess _access;
    private readonly AuthEnforcementOptions _enforcement;

    public EspHomeBuilderController(JwtTokenService jwt, BuilderAccess access, AuthEnforcementOptions enforcement)
    {
        _jwt = jwt;
        _access = access;
        _enforcement = enforcement;
    }

    /// <summary>Выдать пропуск текущему пользователю. Только хозяину (<c>system.admin</c>).</summary>
    [HttpPost("session")]
    [Authorize(Policy = WellKnownPermissions.SystemAdmin)]
    public IActionResult OpenSession()
    {
        // Вход выключен (разработка) — проверка ниже пускает всех, пропуск не нужен.
        if (!_enforcement.Enabled) return NoContent();

        var userId = User.FindFirst(JwtRegisteredClaimNames.Sub)?.Value;
        if (string.IsNullOrEmpty(userId)) return Unauthorized();

        var (token, expiresAt) = _jwt.CreateBuilderToken(userId, Lifetime);
        Response.Cookies.Append(CookieName, token, CookieOptions(expiresAt));
        _access.Forget(userId); // свежая выдача — свежая проверка
        return NoContent();
    }

    /// <summary>Погасить пропуск (выход из Домового).</summary>
    [HttpDelete("session")]
    [AllowAnonymous]
    public IActionResult CloseSession()
    {
        if (_enforcement.Enabled && _jwt.ValidateBuilderToken(Request.Cookies[CookieName]) is { } userId)
            _access.Forget(userId);
        Response.Cookies.Delete(CookieName, CookieOptions(null));
        return NoContent();
    }

    /// <summary>
    /// Подзапрос nginx (<c>auth_request</c>) перед каждым запросом к сборщику: 204 — пустить, 401 — нет.
    /// Анонимный по смыслу: проверяет не заголовок Authorization, а куку-пропуск.
    /// </summary>
    [HttpGet("access")]
    [AllowAnonymous]
    public async Task<IActionResult> Access(CancellationToken ct)
    {
        if (!_enforcement.Enabled) return NoContent();

        var userId = _jwt.ValidateBuilderToken(Request.Cookies[CookieName]);
        if (userId is null) return Unauthorized();

        return await _access.IsAllowedAsync(userId, ct) ? NoContent() : Unauthorized();
    }

    private CookieOptions CookieOptions(DateTime? expiresAt) => new()
    {
        HttpOnly = true,
        // Strict: пропуск не уходит со ссылкой с чужого сайта — сборщик открывается только переходом из Домового.
        SameSite = SameSiteMode.Strict,
        Path = CookiePath,
        Secure = IsHttps(),
        Expires = expiresAt is null ? null : new DateTimeOffset(expiresAt.Value, TimeSpan.Zero),
        IsEssential = true,
    };

    // За nginx WebUI шлюз всегда видит http; схему браузера несёт X-Forwarded-Proto.
    private bool IsHttps() =>
        Request.IsHttps
        || string.Equals(Request.Headers["X-Forwarded-Proto"], "https", StringComparison.OrdinalIgnoreCase);
}
