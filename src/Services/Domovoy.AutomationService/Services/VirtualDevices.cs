// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

using Domovoy.Contracts.Capabilities;
using Domovoy.Contracts.Devices;
using Domovoy.Contracts.Messaging;
using Domovoy.MessageBus;

namespace Domovoy.AutomationService.Services;

/// <summary>
/// Publishing for the service's <b>virtual devices</b> — control blocks, system sensors, presence, variables, the
/// tariff and the per-device energy estimate. They behave like an adapter's devices: announced once with
/// <see cref="DeviceDiscoveredV1"/> and kept current with <see cref="DeviceStateReportV1"/>. The envelopes, exchanges
/// and routing keys live here once instead of in every service that owns such a device.
/// </summary>
public static class VirtualDevices
{
    /// <summary>A virtual device's descriptor: made by Domovoy, outside any zone unless one is given.</summary>
    public static DeviceDescriptor Describe(
        Guid deviceId, string name, string adapterSource, string hardwareId, IReadOnlyList<Capability> capabilities,
        string model, Guid zoneId = default) =>
        new(
            Id: deviceId,
            Name: name,
            ZoneId: zoneId,
            Identity: new DeviceIdentity(adapterSource, hardwareId),
            Capabilities: capabilities,
            Manufacturer: "Domovoy",
            Model: model);

    /// <summary>Announce (or re-announce) a virtual device; <paramref name="source"/> is the envelope's actor string.</summary>
    public static Task AnnounceAsync(this IMessageBus bus, DeviceDescriptor descriptor, string source, CancellationToken ct)
    {
        var envelope = Envelope<DeviceDiscoveredV1>.Create(
            MessageTypes.DeviceDiscovered,
            source: source,
            data: new DeviceDiscoveredV1(descriptor),
            subject: descriptor.Id.ToString());
        return bus.PublishAsync(BusTopology.DiscoveryExchange, BusTopology.DeviceDiscoveredKey, envelope, ct);
    }

    /// <summary>Publish a virtual device's current state; <paramref name="source"/> is the envelope's actor string.</summary>
    public static Task PublishStateAsync(
        this IMessageBus bus, Guid deviceId, string source, IReadOnlyDictionary<string, object?> state, CancellationToken ct)
    {
        var envelope = Envelope<DeviceStateReportV1>.Create(
            MessageTypes.DeviceState,
            source: source,
            data: new DeviceStateReportV1(deviceId, state),
            subject: deviceId.ToString());
        return bus.PublishAsync(BusTopology.StateExchange, BusTopology.DeviceStateUpdatedKey, envelope, ct);
    }
}
