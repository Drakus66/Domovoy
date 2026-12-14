// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

using Microsoft.AspNetCore.Mvc;

namespace Domovoy.ApiGateway.Controllers;

/// <summary>
/// Firmware inventory (Epic 4O, phase 1, read-only): which board runs which firmware, at which address, and how
/// it gets updated. Proxies to the DbGateway <c>/api/firmware</c>; readable by whoever may see the devices,
/// like the device read-model itself.
/// </summary>
[ApiController]
[Route("api/firmware")]
public class FirmwareController : ProxyController
{
    public FirmwareController(IHttpClientFactory httpClientFactory) : base(httpClientFactory) { }

    [HttpGet("targets")]
    public Task<IActionResult> List(CancellationToken ct) => Forward("api/firmware/targets", ct);

    /// <summary>The board fronting a device; 404 when no adapter reported one.</summary>
    [HttpGet("targets/by-device/{deviceId:guid}")]
    public Task<IActionResult> ByDevice(Guid deviceId, CancellationToken ct)
        => Forward($"api/firmware/targets/by-device/{deviceId}", ct);
}
