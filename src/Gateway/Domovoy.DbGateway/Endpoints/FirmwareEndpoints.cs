// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

using Domovoy.DbGateway.Stores;

namespace Domovoy.DbGateway.Endpoints;

/// <summary>
/// Firmware inventory (Epic 4O, phase 1, read-only): the boards adapters reported — version, address, how the
/// board gets updated, which devices it fronts. Filled from the bus by <c>FirmwareInventoryConsumer</c>.
/// </summary>
public static class FirmwareEndpoints
{
    public static void MapFirmwareEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/firmware").WithTags("Firmware").WithOpenApi();

        group.MapGet("/targets", async (IFirmwareStore store, CancellationToken ct) =>
            Results.Ok((await store.ListAsync(ct)).Select(FirmwareTargetView.From)));

        group.MapGet("/targets/by-device/{deviceId:guid}", async (Guid deviceId, IFirmwareStore store, CancellationToken ct) =>
            await store.FindByDeviceAsync(deviceId, ct) is { } entry
                ? Results.Ok(FirmwareTargetView.From(entry))
                : Results.NotFound());
    }
}

/// <summary>HTTP shape of a firmware target: the snapshot flattened with the house's own timestamps.</summary>
public sealed record FirmwareTargetView(
    string TargetId,
    string AdapterSource,
    string Name,
    IReadOnlyList<Guid> DeviceIds,
    string? ChipFamily,
    string? Board,
    string? InstalledVersion,
    string? FrameworkVersion,
    string? AvailableVersion,
    string? Address,
    string UpdateMethod,
    bool Sleepy,
    DateTime FirstSeenAt,
    DateTime ReportedAt)
{
    public static FirmwareTargetView From(FirmwareTargetEntry e) => new(
        e.Target.TargetId, e.Target.AdapterSource, e.Target.Name, e.Target.DeviceIds, e.Target.ChipFamily,
        e.Target.Board, e.Target.InstalledVersion, e.Target.FrameworkVersion, e.Target.AvailableVersion, e.Target.Address,
        e.Target.UpdateMethod, e.Target.Sleepy, e.FirstSeenAt, e.ReportedAt);
}
