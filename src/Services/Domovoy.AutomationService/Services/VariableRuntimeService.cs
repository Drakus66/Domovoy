// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

using System.Collections.Concurrent;

using Domovoy.Contracts.Automations;
using Domovoy.Contracts.Capabilities;
using Domovoy.Contracts.Devices;
using Domovoy.Contracts.Messaging;
using Domovoy.MessageBus;

namespace Domovoy.AutomationService.Services;

/// <summary>
/// Projects each global variable (roadmap Epic 3E, Hubitat "Hub Variables") as its own virtual capability
/// device — the "connector-device" requirement: rules read/write a variable exactly like any other device
/// capability (triggers, conditions, the <see cref="ActionType.Command"/> action, control-block port
/// bindings), with no separate variable-reference syntax anywhere else.
///
/// <para>Modeled on <see cref="Blocks.BlockRuntime"/>'s announce/sync pattern crossed with
/// <see cref="SystemSensorService"/>'s Home-device <b>durable-write</b> pattern: unlike the Power device (a
/// live signal that is never persisted), a variable's value must survive a restart, so a command round-trips
/// through the DbGateway before its state is echoed back — see <see cref="HandleCommand"/>.</para>
///
/// <para><b>A write that did not land stays pending.</b> The command's value goes live at once (blackboard, store,
/// state echo); if the DbGateway write fails it is kept as pending and retried every tick, and while pending it wins
/// over the stored value — otherwise the next store refresh would read the old value back and the variable would
/// silently jump back to it.</para>
/// </summary>
public sealed class VariableRuntimeService : BackgroundService
{
    private const string Source = "Variable";
    private static readonly TimeSpan TickInterval = TimeSpan.FromSeconds(15);

    private readonly IMessageBus _bus;
    private readonly VariableStore _store;
    private readonly DeviceRegistry _registry;
    private readonly DbGatewayClient _db;
    private readonly DeviceCommandRouter _commands;
    private readonly ILogger<VariableRuntimeService> _logger;

    // variableId -> (deviceId, type) last announced, so a type change re-announces with the right capability
    // kind and a brand-new variable is picked up without waiting for a restart. The device id is derived once
    // (a SHA-1) per variable, not per command.
    private readonly ConcurrentDictionary<string, (Guid DeviceId, VariableType Type)> _announced = new();

    // deviceId -> variableId, for the command handler (a dictionary lookup instead of a scan over every variable).
    private readonly ConcurrentDictionary<Guid, string> _variableByDevice = new();

    // variableId -> value whose DbGateway write has not landed yet (retried each tick; wins over the store).
    private readonly ConcurrentDictionary<string, object?> _pendingWrites = new(StringComparer.Ordinal);

    public VariableRuntimeService(
        IMessageBus bus, VariableStore store, DeviceRegistry registry, DbGatewayClient db, DeviceCommandRouter commands,
        ILogger<VariableRuntimeService> logger)
    {
        _bus = bus;
        _store = store;
        _registry = registry;
        _db = db;
        _commands = commands;
        _logger = logger;
    }

    /// <summary>Variables whose last write did not reach the DbGateway (for tests and diagnostics).</summary>
    public IReadOnlyCollection<string> PendingWrites => _pendingWrites.Keys.ToList();

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _logger.LogInformation("VariableRuntimeService started (tick {Seconds}s)", TickInterval.TotalSeconds);

        using var timer = new PeriodicTimer(TickInterval);
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await SyncAndPublish(stoppingToken);
            }
            catch (OperationCanceledException) { break; }
            catch (Exception ex)
            {
                _logger.LogError(ex, "VariableRuntimeService tick failed");
            }

            if (!await timer.WaitForNextTickAsync(stoppingToken)) break;
        }
    }

    // Announce any new/changed-type variable, retry pending writes, then publish current state for every variable —
    // every tick, mirroring SystemSensorService's virtual sensors. No deletion path for v1: a variable removed from
    // the store just leaves its capability_devices row stale (acceptable v1 gap — there is no DeviceRemovedV1
    // bus message yet for other services to follow the pattern of); its command route is dropped.
    /// <summary>One sync pass (announce, retry pending writes, publish). Public for tests.</summary>
    public async Task SyncAndPublish(CancellationToken ct)
    {
        var variables = _store.Variables;
        foreach (var variable in variables)
        {
            if (!_announced.TryGetValue(variable.Id, out var known) || known.Type != variable.Type)
            {
                var deviceId = known.DeviceId != Guid.Empty ? known.DeviceId : DeviceIdFactory.Derive(Source, variable.Id);
                await AnnounceDevice(variable, deviceId, ct);
                _announced[variable.Id] = known = (deviceId, variable.Type);
                _variableByDevice[deviceId] = variable.Id;
                _commands.Register(deviceId, HandleCommand);
            }

            if (_pendingWrites.TryGetValue(variable.Id, out var pending))
            {
                variable.Value = pending; // a refresh read the old value back — the pending one is the live one
                if (await _db.SetVariableValueAsync(variable.Id, pending, ct))
                {
                    _pendingWrites.TryRemove(new KeyValuePair<string, object?>(variable.Id, pending));
                    _logger.LogInformation("Variable '{Name}' value persisted after a retry", variable.Name);
                }
            }

            await PublishStateAsync(known.DeviceId, variable.Id, variable.Value, ct);
        }

        var live = variables.Select(v => v.Id).ToHashSet(StringComparer.Ordinal);
        foreach (var (deviceId, variableId) in _variableByDevice)
        {
            if (live.Contains(variableId)) continue;
            _variableByDevice.TryRemove(deviceId, out _);
            _announced.TryRemove(variableId, out _);
            _pendingWrites.TryRemove(variableId, out _);
            _commands.Unregister(deviceId);
        }
    }

    private async Task AnnounceDevice(GlobalVariable variable, Guid deviceId, CancellationToken ct)
    {
        await _bus.AnnounceAsync(
            VirtualDevices.Describe(deviceId, variable.Name, Source, variable.Id, new[] { CapabilityFor(variable.Type) },
                $"variable/{variable.Type}"),
            $"variable:{variable.Id}", ct);
        _logger.LogInformation("Announced variable '{Name}' ({Type}) as device {DeviceId}",
            variable.Name, variable.Type, deviceId);
    }

    private Task PublishStateAsync(Guid deviceId, string variableId, object? value, CancellationToken ct) =>
        _bus.PublishStateAsync(deviceId, $"variable:{variableId}",
            new Dictionary<string, object?> { [CapabilityIds.VariableValue] = value }, ct);

    /// <summary>
    /// Device→durable-write bridge (mirrors <see cref="SystemSensorService.HandleHomeCommand"/>): a command
    /// setting <see cref="CapabilityIds.VariableValue"/> on a variable's virtual device mirrors into the
    /// blackboard immediately (so a same-tick read sees it), persists through the DbGateway (durable — a
    /// variable must survive a restart; a failed write stays pending and is retried), then republishes state
    /// immediately rather than waiting for the next tick. Public for tests.
    /// </summary>
    public async Task HandleCommand(Envelope<DeviceCommandV1> envelope, CancellationToken ct)
    {
        var cmd = envelope.Data;
        if (cmd is null || !cmd.Set.TryGetValue(CapabilityIds.VariableValue, out var raw)) return;
        if (!_variableByDevice.TryGetValue(cmd.DeviceId, out var variableId)) return;

        var variable = _store.Variables.FirstOrDefault(v => v.Id == variableId);
        if (variable is null) return;

        var value = ValueOps.Normalize(raw);

        // Mirror into the local blackboard immediately so a downstream reader composed on this variable
        // (a rule condition, a control-block input) sees the value this same tick — the bus round-trip
        // would otherwise add latency (same rationale as BlockRuntime.HandleCommand).
        _registry.SetValue(cmd.DeviceId, CapabilityIds.VariableValue, value);

        // Also update the cached store instance (GlobalVariable is mutable and this is the same reference the
        // 15s tick republishes): the DbGateway write is durable but the store only re-reads it once per
        // RefreshLoop cycle, so without this the next tick would republish the stale value and briefly revert
        // the change until the refresh lands.
        variable.Value = value;

        _logger.LogInformation("Variable '{Name}' command -> {Value} (by {Source})",
            variable.Name, value, string.IsNullOrEmpty(envelope.Source) ? "unknown" : envelope.Source);
        if (await _db.SetVariableValueAsync(variable.Id, value, ct))
        {
            _pendingWrites.TryRemove(variable.Id, out _);
        }
        else
        {
            _pendingWrites[variable.Id] = value;
            _logger.LogWarning(
                "Variable '{Name}' = {Value} is live but not persisted — the DbGateway write failed; retrying every {Seconds}s",
                variable.Name, value, TickInterval.TotalSeconds);
        }

        await PublishStateAsync(cmd.DeviceId, variable.Id, value, ct);
    }

    private static Capability CapabilityFor(VariableType type) => type switch
    {
        VariableType.Number => WellKnownCapabilities.Number(CapabilityIds.VariableValue, writable: true),
        VariableType.Boolean => WellKnownCapabilities.Boolean(CapabilityIds.VariableValue, true),
        _ => WellKnownCapabilities.Text(CapabilityIds.VariableValue, true),
    };
}
