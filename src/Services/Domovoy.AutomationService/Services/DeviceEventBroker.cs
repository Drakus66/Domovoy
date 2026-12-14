// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

namespace Domovoy.AutomationService.Services;

/// <summary>
/// In-process fan-out of live capability changes (roadmap Epic 3E), separate from the durable
/// <see cref="DeviceRegistry"/> blackboard: <see cref="AutomationEngine"/> publishes every
/// <c>(deviceId, capabilityId, newValue)</c> it sees on the bus, and short-lived waiters subscribe for the
/// duration of a single await — <see cref="ActionExecutor"/>'s <c>WaitForEvent</c> action (event-driven,
/// not polling) and <see cref="RuleRunner"/>'s required-expression live gate (re-evaluate + cancel pending
/// actions when it turns false). A plain C# event is enough: handlers are cheap (a comparison + a
/// <c>TaskCompletionSource</c> set) and always unsubscribe in a <c>finally</c>, so this never accumulates.
///
/// <para>Each handler runs in isolation: a waiter can be unsubscribing on another thread while a change is being
/// published (the invocation list is a snapshot), so a handler may run once after its owner finished and find its
/// state disposed. One handler's exception must never reach the bus handler that published — it would fail the
/// whole state report — nor stop the handlers after it.</para>
/// </summary>
public sealed class DeviceEventBroker
{
    private readonly ILogger<DeviceEventBroker>? _logger;

    public DeviceEventBroker(ILogger<DeviceEventBroker>? logger = null) => _logger = logger;

    public event Action<Guid, string, object?>? StateChanged;

    public void Publish(Guid deviceId, string capabilityId, object? value)
    {
        if (StateChanged is not { } handlers) return;

        foreach (var handler in handlers.GetInvocationList())
        {
            try
            {
                ((Action<Guid, string, object?>)handler)(deviceId, capabilityId, value);
            }
            catch (Exception ex)
            {
                _logger?.LogWarning(ex, "A device-change listener failed on {Device}.{Capability}", deviceId, capabilityId);
            }
        }
    }
}
