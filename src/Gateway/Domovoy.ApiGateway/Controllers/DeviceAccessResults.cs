// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

using Domovoy.Access;
using Domovoy.ApiGateway.Services;

using Microsoft.AspNetCore.Mvc;

namespace Domovoy.ApiGateway.Controllers;

/// <summary>
/// A refused <see cref="DeviceAccessVerdict"/> as an HTTP answer — one shape for every controller that commands
/// devices. 403 carries the machine-readable <c>reason</c> (<see cref="AccessDenial"/>: <c>zone</c>,
/// <c>owner_only</c>, <c>guest</c>, …) for the client to word, an English <c>error</c>, and the device and zone it
/// stopped on; 503 — the access data could not be read, so nothing was sent.
/// </summary>
internal static class DeviceAccessResults
{
    /// <summary>Null when the verdict lets the commands through.</summary>
    public static IActionResult? ToRefusal(this DeviceAccessVerdict verdict)
    {
        if (verdict.Allowed) return null;

        if (verdict.Unavailable)
            return new ObjectResult(new { error = "access data unavailable, nothing was sent", reason = "unavailable" })
            {
                StatusCode = StatusCodes.Status503ServiceUnavailable,
            };

        return new ObjectResult(new
        {
            error = Explain(verdict.Denial),
            reason = verdict.Denial,
            deviceId = verdict.DeviceId,
            zoneId = verdict.ZoneId,
        })
        {
            StatusCode = StatusCodes.Status403Forbidden,
        };
    }

    public static string Explain(string? denial) => denial switch
    {
        AccessDenial.ReadOnly => "this connection may only read",
        AccessDenial.Never => "this action is executed for nobody",
        AccessDenial.Zone => "you may not control devices in this zone",
        AccessDenial.OwnerOnly => "only the owner may do this",
        AccessDenial.RiskAboveDoor => "this connection is not trusted with this action",
        AccessDenial.Permission => "you lack the permission for this action",
        AccessDenial.Guest => "not available to guests",
        _ => "access denied",
    };
}
