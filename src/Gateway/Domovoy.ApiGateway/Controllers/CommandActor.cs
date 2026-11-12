// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

using Microsoft.AspNetCore.Mvc;

namespace Domovoy.ApiGateway.Controllers;

/// <summary>
/// Who of the household is behind a request — one rule for every controller that attributes an action.
/// When authentication is enforced the id comes from the verified JWT subject (<c>sub</c>) — real
/// attribution. When auth is off, the WebUI may still send a <b>self-declared</b> local user (Epic 2E model)
/// in the <c>X-Domovoy-User</c> header — "who of the household is at this browser".
/// </summary>
internal static class CommandActor
{
    /// <summary>The user id, or null when nobody is known (or the value cannot be a plain id).</summary>
    public static string? UserId(ControllerBase controller)
    {
        var userId = controller.User.FindFirst("sub")?.Value
                     ?? controller.Request.Headers["X-Domovoy-User"].FirstOrDefault()?.Trim();
        return string.IsNullOrEmpty(userId) || userId.Length > 64 || userId.Contains(':') ? null : userId;
    }

    /// <summary>The actor-string <c>user:{id}</c>, or null when nobody is known.</summary>
    public static string? User(ControllerBase controller) =>
        UserId(controller) is { } id ? $"user:{id}" : null;
}
