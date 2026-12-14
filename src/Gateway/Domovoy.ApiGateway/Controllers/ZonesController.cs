// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

using Domovoy.Contracts.Security;

using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Domovoy.ApiGateway.Controllers;

/// <summary>
/// Thin reverse proxy for zone management (roadmap P0-3). Forwards CRUD to the DbGateway zone
/// endpoints (<c>/api/zones</c>) over the in-cluster <c>db-gateway</c> HttpClient, mirroring
/// <see cref="CapabilityDevicesController"/>. Zones are a read-model concern (no bus involvement).
/// </summary>
[ApiController]
[Route("api/zones")]
public class ZonesController : ProxyController
{
    public ZonesController(IHttpClientFactory httpClientFactory) : base(httpClientFactory) { }

    [HttpGet]
    public Task<IActionResult> List(CancellationToken ct)
        => Forward("api/zones", ct);

    [HttpGet("{id}")]
    public Task<IActionResult> Get(string id, CancellationToken ct)
        => Forward($"api/zones/{Uri.EscapeDataString(id)}", ct);

    [HttpPost]
    [Authorize(Policy = WellKnownPermissions.ZonesManage)]
    public Task<IActionResult> Create(CancellationToken ct)
        => Forward("api/zones", ct);

    [HttpPut("{id}")]
    [Authorize(Policy = WellKnownPermissions.ZonesManage)]
    public Task<IActionResult> Update(string id, CancellationToken ct)
        => Forward($"api/zones/{Uri.EscapeDataString(id)}", ct);

    [HttpDelete("{id}")]
    [Authorize(Policy = WellKnownPermissions.ZonesManage)]
    public Task<IActionResult> Delete(string id, CancellationToken ct)
        => Forward($"api/zones/{Uri.EscapeDataString(id)}", ct);

    /// <summary>
    /// Who may control the zone (assistant phase 1): guests yes/no, all residents or selected ones. Deciding
    /// who reaches which room is people management, hence <c>users.manage</c> rather than the zone editor's right.
    /// </summary>
    [HttpPut("{id}/access")]
    [Authorize(Policy = WellKnownPermissions.UsersManage)]
    public Task<IActionResult> SetAccess(string id, CancellationToken ct)
        => Forward($"api/zones/{Uri.EscapeDataString(id)}/access", ct);
}
