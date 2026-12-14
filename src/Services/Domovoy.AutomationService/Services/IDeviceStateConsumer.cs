// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

using Domovoy.Contracts.Messaging;

namespace Domovoy.AutomationService.Services;

/// <summary>
/// A part of this service that reacts to device state reports. The service subscribes to state reports <b>once</b>
/// (<see cref="AutomationEngine"/>, queue <c>automation-state</c>): the engine applies the report to the
/// <see cref="DeviceRegistry"/>, fires the rules, then hands the report to each consumer — so a consumer always sees
/// the registry already holding this report's values, and every report is delivered to the process once instead of
/// once per interested part.
/// </summary>
public interface IDeviceStateConsumer
{
    /// <summary>Handle one report, after the registry was updated with it.</summary>
    Task OnStateReportAsync(Envelope<DeviceStateReportV1> envelope, CancellationToken ct);
}
