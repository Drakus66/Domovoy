// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

using System.Text.Json;

using Domovoy.Contracts.Devices;
using Domovoy.Contracts.Home;

namespace Domovoy.AssistantService.Gateway;

// Shapes of the DbGateway answers the tools read. Local on purpose: the assistant reads a handful of
// fields and must keep working when the gateway adds more (System.Text.Json ignores the unknown ones).

public sealed record ZoneDto(
    string Id, string Name, string? ParentZoneId, string? Kind, int Order, ZoneAccess? Access = null);

public sealed record CapabilityDto(
    string Id, string Kind, bool Writable, string? Unit, double? Min, double? Max, double? Step,
    List<string>? Values, bool Synthetic = false);

public sealed record DeviceDto(
    string Id,
    string Name,
    string? Alias,
    string? ZoneId,
    string? Archetype,
    string? AutoArchetype,
    bool IsOnline,
    List<CapabilityDto>? Capabilities,
    Dictionary<string, JsonElement>? State)
{
    /// <summary>Archetype in force: the owner's override, else the classifier's guess.</summary>
    public string EffectiveArchetype =>
        !string.IsNullOrWhiteSpace(Archetype) ? Archetype!
        : !string.IsNullOrWhiteSpace(AutoArchetype) ? AutoArchetype!
        : DeviceArchetypes.Unknown;

    public CapabilityDto? Capability(string id) =>
        Capabilities?.FirstOrDefault(c => string.Equals(c.Id, id, StringComparison.OrdinalIgnoreCase));

    public bool TryGetState(string capabilityId, out JsonElement value)
    {
        value = default;
        return State is not null && State.TryGetValue(capabilityId, out value)
            && value.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null);
    }
}

public sealed record SceneTargetDto(string DeviceId, Dictionary<string, JsonElement>? Set);

public sealed record SceneDto(string Id, string Name, string? Description, List<SceneTargetDto>? Targets);

public sealed record ModeDto(string Mode, string? Source, DateTime UpdatedAt);

public sealed record EventRowDto(
    DateTime Timestamp, string DeviceId, string? ZoneId, string Kind, string CapabilityId,
    JsonElement? OldValue, JsonElement? NewValue, string TriggerSource, string? TriggerId,
    string? CorrelationId = null, string? Initiator = null);

public sealed record AggregateBucketDto(DateTime Timestamp, double Value, double Min, double Max, double Avg, long Count);

public sealed record EnergyDeviceDto(string DeviceId, string Name, string? ZoneId, string? Archetype, string? EnergyRole, double Kwh);

public sealed record EnergyConsumptionDto(
    DateTime From, DateTime To, List<EnergyDeviceDto>? Devices, double ConsumerTotalKwh, double MainsTotalKwh);

public sealed record EnergyCostDto(DateTime From, DateTime To, string? Currency, double TotalKwh, double TotalCost);

public sealed record HomeStoryDto(DateTime Date, string? Paragraph);

public sealed record LocationDto(string? TimeZoneId);

/// <summary>Any document with a display name — rules, blocks, users, tokens.</summary>
public sealed record NamedDto(string? Id, string? Name, string? DisplayName)
{
    public string? Label => !string.IsNullOrWhiteSpace(DisplayName) ? DisplayName : Name;
}
