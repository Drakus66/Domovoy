// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

using System.Text.Json;

using Domovoy.Contracts.Devices;
using Domovoy.Contracts.Firmware;
using Domovoy.Contracts.Messaging;
using Domovoy.Contracts.Plugins;

namespace Domovoy.PluginSupervisor.Plugins.Access;

/// <summary>
/// Which plugin announced which device (plan «учётки плагинов» Ф5). Learned from announcements the guard accepted,
/// kept on the plugins volume (root only) so a supervisor restart does not hold back state until every plugin
/// announces again.
/// </summary>
public sealed class PluginDeviceOwnership
{
    public const string FileName = ".device-owners.json";

    private readonly string? _path;
    private readonly object _gate = new();
    private readonly Dictionary<Guid, string> _owners;

    public PluginDeviceOwnership(string? path = null)
    {
        _path = path;
        _owners = Load(path);
    }

    public bool Owns(string pluginId, Guid deviceId)
    {
        lock (_gate) return _owners.TryGetValue(deviceId, out var owner) && owner == pluginId;
    }

    /// <summary>Records <paramref name="deviceId"/> as <paramref name="pluginId"/>'s.</summary>
    public void Record(string pluginId, Guid deviceId)
    {
        lock (_gate)
        {
            if (_owners.TryGetValue(deviceId, out var owner) && owner == pluginId) return;
            _owners[deviceId] = pluginId;
            Save();
        }
    }

    /// <summary>Forgets an uninstalled plugin's devices.</summary>
    public void Forget(string pluginId)
    {
        lock (_gate)
        {
            var mine = _owners.Where(p => p.Value == pluginId).Select(p => p.Key).ToList();
            if (mine.Count == 0) return;
            foreach (var id in mine) _owners.Remove(id);
            Save();
        }
    }

    private void Save()
    {
        if (_path is null) return;
        try
        {
            var tmp = _path + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(_owners));
            // The supervisor's bookkeeping, like the uid file: which plugin owns which device is not a plugin's to read.
            if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(tmp, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            File.Move(tmp, _path, overwrite: true);
        }
        catch (IOException) { /* in memory it holds; the file is a convenience for restarts */ }
        catch (UnauthorizedAccessException) { }
    }

    private static Dictionary<Guid, string> Load(string? path)
    {
        try
        {
            if (path is not null && File.Exists(path))
                return JsonSerializer.Deserialize<Dictionary<Guid, string>>(File.ReadAllText(path)) ?? new();
        }
        catch (Exception) { /* start empty: plugins announce their devices again */ }
        return new();
    }
}

/// <summary>What the guard decided about one message.</summary>
public sealed record GuardVerdict(bool Allowed, string? Reason, BusRoutes.Route? Route)
{
    public static GuardVerdict Deny(string reason) => new(false, reason, null);
}

/// <summary>
/// The check between a plugin and the house's device messages (plan «учётки плагинов» Ф5). A device id is derived from
/// its source and hardware id (<see cref="DeviceIdFactory"/>), so:
/// <list type="bullet">
/// <item>an announcement passes when its source is one of the plugin's and the id is the one derived from it — a
/// plugin cannot announce a Zigbee device or another plugin's;</item>
/// <item>a state, reachability or firmware report passes only for devices the plugin itself announced.</item>
/// </list>
/// The plugin is known from the routing key the broker let it write, never from the message.
/// </summary>
public static class PluginDeviceGuard
{
    public static GuardVerdict Check(
        string pluginId, IReadOnlyCollection<string> deviceSources, Envelope<JsonElement> envelope,
        PluginDeviceOwnership ownership)
    {
        if (!BusRoutes.RelayedForPlugins.Contains(envelope.Type))
            return GuardVerdict.Deny($"тип {envelope.Type} не передаётся через супервизор");
        var route = BusRoutes.For(envelope.Type)!;

        try
        {
            switch (envelope.Type)
            {
                case MessageTypes.DeviceDiscovered:
                {
                    var device = envelope.Data.Deserialize<DeviceDiscoveredV1>(DomovoyJson.Bus)?.Device;
                    if (device is null) return GuardVerdict.Deny("пустое объявление устройства");
                    var source = device.Identity.AdapterSource;
                    if (!deviceSources.Contains(source))
                        return GuardVerdict.Deny($"источник «{source}» не объявлен плагином");
                    if (string.IsNullOrWhiteSpace(device.Identity.HardwareId)
                        || DeviceIdFactory.Derive(source, device.Identity.HardwareId) != device.Id)
                        return GuardVerdict.Deny($"id устройства {device.Id} не выведен из источника «{source}» и его аппаратного id");
                    ownership.Record(pluginId, device.Id);
                    return new GuardVerdict(true, null, route);
                }
                case MessageTypes.DeviceState:
                {
                    var report = envelope.Data.Deserialize<DeviceStateReportV1>(DomovoyJson.Bus);
                    return OwnedOrDeny(report?.DeviceId, pluginId, ownership, route);
                }
                case MessageTypes.DeviceOnlineChanged:
                {
                    var change = envelope.Data.Deserialize<DeviceOnlineChangedV1>(DomovoyJson.Bus);
                    return OwnedOrDeny(change?.DeviceId, pluginId, ownership, route);
                }
                case MessageTypes.FirmwareInventoryReported:
                {
                    var target = envelope.Data.Deserialize<FirmwareInventoryReportedV1>(DomovoyJson.Bus)?.Target;
                    if (target is null) return GuardVerdict.Deny("пустой отчёт о прошивке");
                    if (!deviceSources.Contains(target.AdapterSource))
                        return GuardVerdict.Deny($"источник «{target.AdapterSource}» не объявлен плагином");
                    var foreign = target.DeviceIds.Where(id => !ownership.Owns(pluginId, id)).Select(id => (Guid?)id).FirstOrDefault();
                    return foreign is null
                        ? new GuardVerdict(true, null, route)
                        : GuardVerdict.Deny($"устройство {foreign} не объявлено этим плагином");
                }
                case MessageTypes.PluginSettingsSchema:
                {
                    // The supervisor files the schema under the id in it: another plugin's would let a plugin rewrite
                    // that plugin's settings (unmark a secret), a crafted one would name a path.
                    var schema = envelope.Data.Deserialize<PluginSettingsSchemaV1>(DomovoyJson.Bus);
                    return string.Equals(schema?.PluginId, pluginId, StringComparison.Ordinal)
                        ? new GuardVerdict(true, null, route)
                        : GuardVerdict.Deny($"схема настроек названа «{schema?.PluginId}», а не именем плагина");
                }
            }
        }
        catch (JsonException ex)
        {
            return GuardVerdict.Deny($"не разобрано: {ex.Message}");
        }

        return GuardVerdict.Deny($"тип {envelope.Type} не проверяется");
    }

    private static GuardVerdict OwnedOrDeny(Guid? deviceId, string pluginId, PluginDeviceOwnership ownership, BusRoutes.Route route) =>
        deviceId is { } id && ownership.Owns(pluginId, id)
            ? new GuardVerdict(true, null, route)
            : GuardVerdict.Deny($"устройство {deviceId} не объявлено этим плагином");
}
