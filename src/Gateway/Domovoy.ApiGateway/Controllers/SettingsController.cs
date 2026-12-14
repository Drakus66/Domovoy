// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

using System.Text.Json.Nodes;

using Domovoy.ApiGateway.Services;

using Domovoy.Contracts.Security;

using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Domovoy.ApiGateway.Controllers;

/// <summary>
/// Thin reverse proxy for installation settings (roadmap Epic 2K). Forwards the site-location document,
/// offline timezone lookup and the optional geocode helpers to the DbGateway settings endpoints
/// (<c>/api/settings/*</c>), mirroring <see cref="RolesController"/>. The query string is relayed verbatim
/// so the coordinate/geocode GETs keep their parameters.
/// <para>Reading is open to every signed-in user (the pages show the house's settings to everyone); changing them is
/// the administrator's (<c>system.admin</c>), the intelligence-layer switches — <c>models.manage</c>. The OwnTracks
/// ingest token is a secret: without <c>system.admin</c> the presence settings come without it.</para>
/// </summary>
[ApiController]
[Route("api/settings")]
public class SettingsController : ProxyController
{
    private readonly IAuthorizationService _authorization;
    private readonly PresenceIngestToken _presenceToken;

    public SettingsController(
        IHttpClientFactory httpClientFactory, IAuthorizationService authorization, PresenceIngestToken presenceToken)
        : base(httpClientFactory)
    {
        _authorization = authorization;
        _presenceToken = presenceToken;
    }

    /// <summary>Also for plugins with the <c>settings.location.read</c> scope (the commute planner's origin).</summary>
    [HttpGet("location")]
    [Authorize(Policy = PluginScopePolicies.LocationRead)]
    public Task<IActionResult> GetLocation(CancellationToken ct)
        => Forward("api/settings/location", ct);

    [HttpPut("location")]
    [Authorize(Policy = WellKnownPermissions.SystemAdmin)]
    public Task<IActionResult> PutLocation(CancellationToken ct)
        => Forward("api/settings/location", ct);

    [HttpGet("timezone")]
    public Task<IActionResult> Timezone(CancellationToken ct)
        => Forward("api/settings/timezone", ct);

    /// <summary>Also for plugins with the <c>settings.geocode</c> scope.</summary>
    [HttpGet("geocode")]
    [Authorize(Policy = PluginScopePolicies.Geocode)]
    public Task<IActionResult> Geocode(CancellationToken ct)
        => Forward("api/settings/geocode", ct);

    [HttpGet("reverse-geocode")]
    public Task<IActionResult> ReverseGeocode(CancellationToken ct)
        => Forward("api/settings/reverse-geocode", ct);

    [HttpGet("calendar")]
    public Task<IActionResult> GetCalendar(CancellationToken ct)
        => Forward("api/settings/calendar", ct);

    [HttpPut("calendar")]
    [Authorize(Policy = WellKnownPermissions.SystemAdmin)]
    public Task<IActionResult> PutCalendar(CancellationToken ct)
        => Forward("api/settings/calendar", ct);

    [HttpPost("calendar/import")]
    [Authorize(Policy = WellKnownPermissions.SystemAdmin)]
    public Task<IActionResult> ImportHolidays(CancellationToken ct)
        => Forward("api/settings/calendar/import", ct);

    [HttpGet("tariff")]
    public Task<IActionResult> GetTariff(CancellationToken ct)
        => Forward("api/settings/tariff", ct);

    [HttpPut("tariff")]
    [Authorize(Policy = WellKnownPermissions.SystemAdmin)]
    public Task<IActionResult> PutTariff(CancellationToken ct)
        => Forward("api/settings/tariff", ct);

    [HttpGet("load-management")]
    public Task<IActionResult> GetLoadManagement(CancellationToken ct)
        => Forward("api/settings/load-management", ct);

    [HttpPut("load-management")]
    [Authorize(Policy = WellKnownPermissions.SystemAdmin)]
    public Task<IActionResult> PutLoadManagement(CancellationToken ct)
        => Forward("api/settings/load-management", ct);

    // Intelligence-layer switches (roadmap Epic 3I) — read by the Settings page and the ML page banner.
    [HttpGet("ml")]
    public Task<IActionResult> GetMl(CancellationToken ct)
        => Forward("api/settings/ml", ct);

    [HttpPut("ml")]
    [Authorize(Policy = WellKnownPermissions.ModelsManage)]
    public Task<IActionResult> PutMl(CancellationToken ct)
        => Forward("api/settings/ml", ct);

    // Presence-layer settings (roadmap Epic 3D) — geofence radius, away-grace, OwnTracks ingest token.
    // Without system.admin the document comes with the token blanked: it lets anyone post presence.
    [HttpGet("presence")]
    public async Task<IActionResult> GetPresence(CancellationToken ct)
    {
        if ((await _authorization.AuthorizeAsync(User, WellKnownPermissions.SystemAdmin)).Succeeded)
            return await Forward("api/settings/presence", ct);

        var client = HttpClientFactory.CreateClient(UpstreamClient);
        using var request = new HttpRequestMessage(HttpMethod.Get, "api/settings/presence");
        var result = await SendUpstreamAsync(client, request, ct);
        if (result is not ProxyResult { StatusCode: >= 200 and < 300 } upstream) return result;

        var settings = await upstream.ReadJsonObjectAsync(ct);
        if (settings is null) return result;
        foreach (var name in settings.Select(p => p.Key).ToList())
            if (string.Equals(name, "ownTracksToken", StringComparison.OrdinalIgnoreCase))
                settings[name] = null;
        return Ok(settings);
    }

    [HttpPut("presence")]
    [Authorize(Policy = WellKnownPermissions.SystemAdmin)]
    public async Task<IActionResult> PutPresence(CancellationToken ct)
    {
        var result = await Forward("api/settings/presence", ct);
        // The ingest endpoint caches the token; a new one must count from the next report.
        _presenceToken.Invalidate();
        return result;
    }

    // Notification-discipline settings (roadmap Epic 3F) — per-type channel routing, rate-limit, safety floor.
    [HttpGet("notifications")]
    public Task<IActionResult> GetNotifications(CancellationToken ct)
        => Forward("api/settings/notifications", ct);

    [HttpPut("notifications")]
    [Authorize(Policy = WellKnownPermissions.SystemAdmin)]
    public Task<IActionResult> PutNotifications(CancellationToken ct)
        => Forward("api/settings/notifications", ct);
}
