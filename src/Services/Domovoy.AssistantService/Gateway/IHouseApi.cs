// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

using Domovoy.Contracts.Home;
using Domovoy.Contracts.Security;

namespace Domovoy.AssistantService.Gateway;

/// <summary>
/// Everything the house tools read from or write to the house's data, behind one seam so the tools are
/// testable without a gateway. Reads that fail return <c>null</c> (a picture) or an empty list (a feed):
/// a tool says "no data" in words rather than throwing at the client.
/// </summary>
public interface IHouseApi
{
    Task<IReadOnlyList<ZoneView>?> GetZonesAsync(CancellationToken ct);
    Task<IReadOnlyList<DeviceDto>?> GetDevicesAsync(CancellationToken ct);
    Task<IReadOnlyList<SceneDto>?> GetScenesAsync(CancellationToken ct);

    Task<HomeModeView?> GetModeAsync(CancellationToken ct);
    Task<IReadOnlyList<string>> GetModeOptionsAsync(CancellationToken ct);

    /// <summary>Sets the house mode with an actor-string source; false when the gateway refused.</summary>
    Task<bool> SetModeAsync(string mode, string source, CancellationToken ct);

    Task<IReadOnlyList<EventRowDto>> GetEventsAsync(
        string deviceId, string? capabilityId, string? kind, DateTime? from, int limit, CancellationToken ct);

    Task<IReadOnlyList<AggregateBucketDto>> GetAggregateAsync(
        string deviceId, string capabilityId, DateTime from, DateTime to, string bucket, CancellationToken ct);

    Task<EnergyConsumptionDto?> GetEnergyConsumptionAsync(DateTime from, DateTime to, CancellationToken ct);
    Task<EnergyCostDto?> GetEnergyCostAsync(DateTime from, DateTime to, CancellationToken ct);

    Task<IReadOnlyList<HomeStoryDto>> GetHomeStoryAsync(DateTime from, DateTime to, CancellationToken ct);

    Task<string?> GetSiteTimeZoneAsync(CancellationToken ct);

    /// <summary>Display name of a rule / block / user / assistant token, or null when unknown.</summary>
    Task<string?> GetNameAsync(string kind, string id, CancellationToken ct);

    Task<AssistantTokenVerifyResult?> VerifyTokenAsync(string secret, CancellationToken ct);
}
