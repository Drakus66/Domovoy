// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

using Domovoy.Contracts.Firmware;

namespace Domovoy.DbGateway.Stores;

/// <summary>
/// A firmware target as the house keeps it (Epic 4O, phase 1): the adapter's latest snapshot plus when the
/// house first saw the board and when the adapter last reported it.
/// </summary>
public sealed record FirmwareTargetEntry(FirmwareTargetV1 Target, DateTime FirstSeenAt, DateTime ReportedAt);

/// <summary>
/// Firmware inventory, behind the storage-abstraction seam of Epic 3H: domain operations only, no driver types.
/// </summary>
public interface IFirmwareStore
{
    /// <summary>Replaces the target's snapshot, keeping when it was first seen.</summary>
    Task UpsertAsync(FirmwareTargetV1 target, DateTime reportedAt, CancellationToken ct = default);

    /// <summary>Every known target, by adapter and name.</summary>
    Task<IReadOnlyList<FirmwareTargetEntry>> ListAsync(CancellationToken ct = default);

    /// <summary>The target that fronts the device, if any adapter reported one.</summary>
    Task<FirmwareTargetEntry?> FindByDeviceAsync(Guid deviceId, CancellationToken ct = default);
}
