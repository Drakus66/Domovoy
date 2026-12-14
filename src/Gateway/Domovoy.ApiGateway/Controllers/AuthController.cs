// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

using System.Net.Http.Json;

using Domovoy.ApiGateway.Services;
using Domovoy.Contracts.Security;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Domovoy.ApiGateway.Controllers;

/// <summary>
/// Local authentication edge (mobile-app / remote-access track). Verifies credentials against the DbGateway
/// credential store, mints the JWT access/refresh pair, and exposes the current identity. This is the ONLY
/// public surface that touches passwords; the plaintext is forwarded once to the in-cluster DbGateway and never
/// stored here.
///
/// <para><b>Enforcement flag.</b> When <c>JwtSettings:Enabled</c> is off (dev / integration tests) every endpoint
/// returns a synthetic admin session so the UI's login flow is a no-op and the API stays open. When on, login is
/// real and the rest of the gateway is gated by the fallback + permission policies.</para>
/// </summary>
[ApiController]
[Route("api/auth")]
public class AuthController : ControllerBase
{
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly JwtTokenService _jwt;
    private readonly UserInfoClient _users;
    private readonly LoginThrottle _throttle;
    private readonly bool _enabled;
    private readonly ILogger<AuthController> _logger;

    public AuthController(
        IHttpClientFactory httpClientFactory,
        JwtTokenService jwt,
        UserInfoClient users,
        LoginThrottle throttle,
        IConfiguration config,
        ILogger<AuthController> logger)
    {
        _httpClientFactory = httpClientFactory;
        _jwt = jwt;
        _users = users;
        _throttle = throttle;
        _enabled = config.GetSection("JwtSettings").GetValue<bool>("Enabled");
        _logger = logger;
    }

    [HttpPost("login")]
    [AllowAnonymous]
    public async Task<IActionResult> Login([FromBody] LoginRequest req, CancellationToken ct)
    {
        if (!_enabled)
            return Ok(SyntheticSession());

        if (string.IsNullOrWhiteSpace(req.Username) || string.IsNullOrWhiteSpace(req.Password))
            return Unauthorized(new { error = "invalid credentials" });

        // The client address is the real one: UseForwardedHeaders takes it from the trusted proxy (nginx), so the
        // key is not the same for everyone behind it and a stranger cannot lock the owner out.
        var throttleKey = LoginThrottle.Key(req.Username, HttpContext.Connection.RemoteIpAddress?.ToString());
        if (!_throttle.TryBegin(throttleKey, out var retryAfter))
        {
            Response.Headers["Retry-After"] = ((int)Math.Ceiling(retryAfter.TotalSeconds)).ToString();
            return StatusCode(StatusCodes.Status429TooManyRequests, new { error = "too many attempts, try again later" });
        }

        var client = _httpClientFactory.CreateClient("db-gateway");
        VerifyCredentialsResponse? verify;
        try
        {
            var upstream = await client.PostAsJsonAsync(
                "api/auth/verify-credentials",
                new VerifyCredentialsRequest(req.Username.Trim(), req.Password), ct);
            verify = await upstream.Content.ReadFromJsonAsync<VerifyCredentialsResponse>(cancellationToken: ct);
        }
        catch (Exception ex)
        {
            _throttle.Refund(throttleKey);
            _logger.LogError(ex, "Credential verification failed to reach the DbGateway");
            return StatusCode(StatusCodes.Status503ServiceUnavailable, new { error = "auth backend unavailable" });
        }

        if (verify is null || !verify.Success || verify.User is null)
            return Unauthorized(new { error = "invalid credentials" });

        _throttle.Succeeded(throttleKey);
        return Ok(BuildSession(verify.User));
    }

    [HttpPost("refresh")]
    [AllowAnonymous]
    public async Task<IActionResult> Refresh([FromBody] RefreshRequest req, CancellationToken ct)
    {
        if (!_enabled)
            return Ok(SyntheticSession());

        var userId = _jwt.ValidateRefreshToken(req.RefreshToken);
        if (userId is null)
            return Unauthorized(new { error = "invalid refresh token" });

        // Always the live account, never a cached one: refresh is where a disabled user or a removed role ends.
        var lookup = await _users.LookupAsync(userId, ct);
        switch (lookup.Status)
        {
            case UserLookupStatus.Found:
                return Ok(BuildSession(lookup.User!));
            case UserLookupStatus.Unavailable:
                _logger.LogError("Refresh failed to reach the DbGateway");
                return StatusCode(StatusCodes.Status503ServiceUnavailable, new { error = "auth backend unavailable" });
            default:
                return Unauthorized(new { error = "user no longer valid" });
        }
    }

    // Protected by the fallback policy when enforcement is on; open (and synthetic) when it's off.
    [HttpGet("me")]
    public IActionResult Me()
    {
        if (!_enabled)
            return Ok(SyntheticSession().User);

        var id = User.FindFirst("sub")?.Value;
        if (string.IsNullOrEmpty(id))
            return Unauthorized();

        var info = new AuthUserInfo(
            id,
            User.FindFirst(JwtTokenService.NameClaim)?.Value ?? string.Empty,
            User.FindFirst(JwtTokenService.DisplayNameClaim)?.Value ?? string.Empty,
            User.FindFirst("email")?.Value,
            User.FindAll(JwtTokenService.RoleClaim).Select(c => c.Value).ToList(),
            User.FindAll(AuthConstants.PermissionClaim).Select(c => c.Value).ToList());
        return Ok(info);
    }

    [HttpPost("logout")]
    public IActionResult Logout()
    {
        // v1 is stateless: the client drops its tokens. Server-side revocation lives with disabling the user
        // (refresh re-checks Enabled, so a disabled account dies within one access-token lifetime).
        // The ESPHome builder pass is a cookie, not a client-held token, so the server drops it here: logging
        // out of Domovoy closes the builder tab's way in too.
        Response.Cookies.Delete(EspHomeBuilderController.CookieName, new CookieOptions
        {
            Path = EspHomeBuilderController.CookiePath,
            HttpOnly = true,
            SameSite = SameSiteMode.Strict,
        });
        return NoContent();
    }

    [HttpPost("change-password")]
    public async Task<IActionResult> ChangePassword([FromBody] SetPasswordRequest req, CancellationToken ct)
    {
        if (!_enabled)
            return NoContent();

        var id = User.FindFirst("sub")?.Value;
        if (string.IsNullOrEmpty(id))
            return Unauthorized();

        // Self-service change: the current password is mandatory here (an admin reset of someone else's password
        // goes through UsersController → users.manage, not this self endpoint).
        if (string.IsNullOrWhiteSpace(req.CurrentPassword))
            return BadRequest(new { error = "current password is required" });

        var client = _httpClientFactory.CreateClient("db-gateway");
        var upstream = await client.PutAsJsonAsync(
            $"api/users/{Uri.EscapeDataString(id)}/password",
            new SetPasswordRequest(req.NewPassword, req.CurrentPassword), ct);

        return StatusCode((int)upstream.StatusCode);
    }

    private LoginResponse BuildSession(AuthUserInfo user)
    {
        var (access, expiresAt) = _jwt.CreateAccessToken(user);
        var refresh = _jwt.CreateRefreshToken(user.Id);
        return new LoginResponse(access, refresh, expiresAt, user);
    }

    // Dev/no-enforcement session: an admin with the full permission set and empty tokens (the WebUI treats an
    // empty access token as "auth disabled, send no Authorization header").
    private static LoginResponse SyntheticSession()
    {
        var user = new AuthUserInfo(
            "dev-admin",
            "admin",
            "Administrator (dev)",
            null,
            new List<string> { "admin" },
            WellKnownPermissions.All.ToList());
        return new LoginResponse(string.Empty, string.Empty, DateTime.UtcNow.AddYears(1), user);
    }

}
