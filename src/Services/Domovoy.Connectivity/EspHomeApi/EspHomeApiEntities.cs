// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

using Domovoy.Connectivity.Adapters;
using Domovoy.Connectivity.EspHomeApi.Messages;
using Domovoy.Contracts.Capabilities;

using Google.Protobuf;

namespace Domovoy.Connectivity.EspHomeApi;

/// <summary>
/// One capability of a board reached over the native API: the entity it lives on (<see cref="Key"/>), how its state
/// message reads as a normalized value, and how a command value becomes a request. Several channels may share an
/// entity (a light's on/off and brightness).
/// </summary>
/// <param name="Decode">The entity's state message → the value; null drops the sample (missing state, NaN).</param>
/// <param name="Encode">A command value → the request; null when the value is not understood. Null for read-only.</param>
internal sealed record ApiChannel(
    string CapabilityId, Capability Capability, uint Key, Func<IMessage, object?> Decode, Func<object?, IMessage?>? Encode);

/// <summary>
/// ESPHome entities announced over the native API (<c>ListEntities*Response</c>) → capability channels (Epic 4Q,
/// Ш3 §6). The capability ids are decided by <see cref="EspHomeEntityMap"/>, as for the same board over MQTT, and the
/// values are scaled the way the MQTT side scales them (brightness and positions 0…100, a fan's level as percent),
/// so a board keeps its capabilities and their meaning whichever channel leads.
/// <para>Skipped: entities disabled by default; entity types MQTT does not map either (camera, siren, media, …).
/// Over and above MQTT: <c>text_sensor</c> as a read-only text (MQTT announces it as a <c>sensor</c> and gets no
/// value from a non-number).</para>
/// </summary>
internal static class EspHomeApiEntities
{
    /// <summary>The channels of a board, last one per capability id (as the MQTT side keeps them).</summary>
    public static IReadOnlyList<ApiChannel> Build(IEnumerable<IMessage> entities, DeviceInfoResponse info)
    {
        var byCapability = new Dictionary<string, ApiChannel>(StringComparer.Ordinal);
        foreach (var entity in entities)
            foreach (var channel in ChannelsOf(entity, info))
                byCapability[channel.CapabilityId] = channel;
        return byCapability.Values.ToList();
    }

    /// <summary>The entity key a state message is about (field 1 of every <c>*StateResponse</c> and of <c>EventResponse</c>).</summary>
    public static uint? KeyOf(IMessage message) =>
        message.Descriptor.FindFieldByName("key") is { FieldType: Google.Protobuf.Reflection.FieldType.Fixed32 } field
            ? (uint)field.Accessor.GetValue(message)
            : null;

    /// <summary>
    /// The object id of an entity: as sent, or — the API sends it empty since 1.14 — computed the way the board does
    /// for its MQTT topics (per UTF-8 byte), so the custom capability ids match the MQTT side's.
    /// </summary>
    public static string ObjectIdOf(string objectId, string name, DeviceInfoResponse info) =>
        objectId.Length > 0 ? objectId : EspHomeObjectId.Compute(name, info.FriendlyName, info.Name, info.MacAddress);

    private static IEnumerable<ApiChannel> ChannelsOf(IMessage entity, DeviceInfoResponse info)
    {
        switch (entity)
        {
            case ListEntitiesSensorResponse e when !e.DisabledByDefault:
            {
                var capId = EspHomeEntityMap.SensorCapabilityId(Opt(e.DeviceClass), Oid(e.ObjectId, e.Name, info));
                var decimals = e.AccuracyDecimals;
                yield return new ApiChannel(capId, WellKnownCapabilities.Number(capId, Opt(e.UnitOfMeasurement), writable: false), e.Key,
                    m => m is SensorStateResponse { MissingState: false } s && float.IsFinite(s.State) ? Round(s.State, decimals) : null,
                    null);
                break;
            }

            case ListEntitiesBinarySensorResponse e when !e.DisabledByDefault:
            {
                var capId = EspHomeEntityMap.BinarySensorCapabilityId(Opt(e.DeviceClass), Oid(e.ObjectId, e.Name, info));
                yield return new ApiChannel(capId, WellKnownCapabilities.Boolean(capId, writable: false), e.Key,
                    m => m is BinarySensorStateResponse { MissingState: false } s ? s.State : null, null);
                break;
            }

            case ListEntitiesSwitchResponse e when !e.DisabledByDefault:
                yield return new ApiChannel(CapabilityIds.OnOff, WellKnownCapabilities.OnOff(writable: true), e.Key,
                    m => m is SwitchStateResponse { MissingState: false } s ? s.State : null,
                    v => CapabilityValue.AsBool(v) is { } on ? new SwitchCommandRequest { Key = e.Key, State = on } : null);
                break;

            case ListEntitiesLightResponse e when !e.DisabledByDefault:
            {
                yield return new ApiChannel(CapabilityIds.OnOff, WellKnownCapabilities.OnOff(writable: true), e.Key,
                    m => m is LightStateResponse s ? s.State : null,
                    v => CapabilityValue.AsBool(v) is { } on ? new LightCommandRequest { Key = e.Key, HasState = true, State = on } : null);

                // A colour mode with the brightness capability bit (ESPHome's ColorCapability::BRIGHTNESS = 2).
                if (e.SupportedColorModes.Any(mode => ((int)mode & 2) != 0))
                    yield return new ApiChannel(CapabilityIds.Brightness, WellKnownCapabilities.Brightness(writable: true), e.Key,
                        m => m is LightStateResponse s && float.IsFinite(s.Brightness)
                            ? (int)Math.Round(Math.Clamp(s.Brightness, 0, 1) * 100.0) : null,
                        v => CapabilityValue.AsNumber(v) is { } percent
                            ? new LightCommandRequest
                            {
                                Key = e.Key, HasState = true, State = true,
                                HasBrightness = true, Brightness = (float)(Math.Clamp(percent, 0, 100) / 100.0),
                            }
                            : null);
                break;
            }

            case ListEntitiesCoverResponse e when !e.DisabledByDefault:
            {
                var supportsPosition = e.SupportsPosition;
                yield return new ApiChannel(CapabilityIds.OnOff, WellKnownCapabilities.OnOff(writable: true), e.Key,
                    m => m is CoverStateResponse s ? Opened((int)s.CurrentOperation, s.Position, supportsPosition) : null,
                    v => CapabilityValue.AsBool(v) is { } open
                        ? new CoverCommandRequest { Key = e.Key, HasPosition = true, Position = open ? 1f : 0f } : null);
                if (supportsPosition)
                    yield return new ApiChannel(CapabilityIds.Position,
                        WellKnownCapabilities.Number(CapabilityIds.Position, "%", 0, 100, 1, writable: true), e.Key,
                        m => m is CoverStateResponse s && float.IsFinite(s.Position) ? Math.Round(Math.Clamp(s.Position, 0, 1) * 100.0) : null,
                        v => CapabilityValue.AsNumber(v) is { } percent
                            ? new CoverCommandRequest { Key = e.Key, HasPosition = true, Position = (float)(Math.Clamp(percent, 0, 100) / 100.0) }
                            : null);
                break;
            }

            case ListEntitiesValveResponse e when !e.DisabledByDefault:
            {
                if (e.SupportsPosition)
                {
                    yield return new ApiChannel(CapabilityIds.Valve,
                        WellKnownCapabilities.Number(CapabilityIds.Valve, "%", 0, 100, 1, writable: true), e.Key,
                        m => m is ValveStateResponse s && float.IsFinite(s.Position) ? (int)Math.Round(Math.Clamp(s.Position, 0, 1) * 100.0) : null,
                        v => CapabilityValue.AsNumber(v) is { } percent
                            ? new ValveCommandRequest { Key = e.Key, HasPosition = true, Position = (float)(Math.Clamp(percent, 0, 100) / 100.0) }
                            : null);
                    break;
                }
                yield return new ApiChannel(CapabilityIds.OnOff, WellKnownCapabilities.OnOff(writable: true), e.Key,
                    m => m is ValveStateResponse s ? Opened((int)s.CurrentOperation, s.Position, supportsPosition: false) : null,
                    v => CapabilityValue.AsBool(v) is { } open
                        ? new ValveCommandRequest { Key = e.Key, HasPosition = true, Position = open ? 1f : 0f } : null);
                break;
            }

            case ListEntitiesClimateResponse e when !e.DisabledByDefault:
                foreach (var channel in ClimateChannels(e)) yield return channel;
                break;

            case ListEntitiesFanResponse e when !e.DisabledByDefault:
            {
                yield return new ApiChannel(CapabilityIds.OnOff, WellKnownCapabilities.OnOff(writable: true), e.Key,
                    m => m is FanStateResponse s ? s.State : null,
                    v => CapabilityValue.AsBool(v) is { } on ? new FanCommandRequest { Key = e.Key, HasState = true, State = on } : null);
                if (e.SupportsSpeed && e.SupportedSpeedCount > 0)
                {
                    double levels = e.SupportedSpeedCount;
                    yield return new ApiChannel(CapabilityIds.FanSpeed,
                        WellKnownCapabilities.Number(CapabilityIds.FanSpeed, "%", 0, 100, 1, writable: true), e.Key,
                        m => m is FanStateResponse s ? EspHomeEntityMap.FanLevelToPercent(s.SpeedLevel, levels) : null,
                        v =>
                        {
                            if (CapabilityValue.AsNumber(v) is not { } percent) return null;
                            var level = (int)EspHomeEntityMap.FanPercentToLevel(percent, levels);
                            return level == 0
                                ? new FanCommandRequest { Key = e.Key, HasState = true, State = false }
                                : new FanCommandRequest { Key = e.Key, HasState = true, State = true, HasSpeedLevel = true, SpeedLevel = level };
                        });
                }
                break;
            }

            case ListEntitiesNumberResponse e when !e.DisabledByDefault:
            {
                var capId = EspHomeEntityMap.NumberCapabilityId(Opt(e.DeviceClass), Oid(e.ObjectId, e.Name, info));
                var decimals = DecimalsOf(e.Step);
                yield return new ApiChannel(capId,
                    WellKnownCapabilities.Number(capId, Opt(e.UnitOfMeasurement), e.MinValue, e.MaxValue, e.Step, writable: true), e.Key,
                    m => m is NumberStateResponse { MissingState: false } s && float.IsFinite(s.State) ? Round(s.State, decimals) : null,
                    v => CapabilityValue.AsNumber(v) is { } n ? new NumberCommandRequest { Key = e.Key, State = (float)n } : null);
                break;
            }

            case ListEntitiesSelectResponse e when !e.DisabledByDefault && e.Options.Count > 0:
            {
                var capId = EspHomeEntityMap.CustomId(Oid(e.ObjectId, e.Name, info));
                yield return new ApiChannel(capId, WellKnownCapabilities.Enum(capId, e.Options.ToList(), writable: true), e.Key,
                    m => m is SelectStateResponse { MissingState: false } s && s.State.Length > 0 ? s.State : null,
                    v => CapabilityValue.AsString(v) is { Length: > 0 } option ? new SelectCommandRequest { Key = e.Key, State = option } : null);
                break;
            }

            case ListEntitiesLockResponse e when !e.DisabledByDefault:
                yield return new ApiChannel(CapabilityIds.Lock, WellKnownCapabilities.Lock(writable: true), e.Key,
                    m => m is LockStateResponse s
                        ? s.State switch { LockState.Locked => true, LockState.Unlocked => false, _ => null }
                        : null,
                    v => CapabilityValue.AsBool(v) is { } locked
                        ? new LockCommandRequest { Key = e.Key, Command = locked ? LockCommand.LockLock : LockCommand.LockUnlock }
                        : null);
                break;

            case ListEntitiesButtonResponse e when !e.DisabledByDefault:
            {
                var capId = EspHomeEntityMap.CustomId(Oid(e.ObjectId, e.Name, info));
                var cap = new Capability(capId, CapabilityKind.Action,
                    new Dictionary<string, object?> { [CapabilityAttributeKeys.Writable] = true });
                yield return new ApiChannel(capId, cap, e.Key, _ => null, _ => new ButtonCommandRequest { Key = e.Key });
                break;
            }

            case ListEntitiesEventResponse e when !e.DisabledByDefault && e.EventTypes.Count > 0:
            {
                var capId = EspHomeEntityMap.CustomId(Oid(e.ObjectId, e.Name, info));
                yield return new ApiChannel(capId, WellKnownCapabilities.Enum(capId, e.EventTypes.ToList(), writable: false), e.Key,
                    m => m is EventResponse s && s.EventType.Length > 0 ? s.EventType : null, null);
                break;
            }

            case ListEntitiesTextResponse e when !e.DisabledByDefault:
            {
                var capId = EspHomeEntityMap.CustomId(Oid(e.ObjectId, e.Name, info));
                yield return new ApiChannel(capId, WellKnownCapabilities.Text(capId, writable: true), e.Key,
                    m => m is TextStateResponse { MissingState: false } s ? s.State : null,
                    v => new TextCommandRequest { Key = e.Key, State = CapabilityValue.AsString(v) ?? "" });
                break;
            }

            case ListEntitiesTextSensorResponse e when !e.DisabledByDefault:
            {
                var capId = EspHomeEntityMap.CustomId(Oid(e.ObjectId, e.Name, info));
                yield return new ApiChannel(capId, WellKnownCapabilities.Text(capId, writable: false), e.Key,
                    m => m is TextSensorStateResponse { MissingState: false } s ? s.State : null, null);
                break;
            }
        }
    }

    // Thermostat, as ESPHome's MQTT climate announces it: a setpoint unless the target is a low/high pair, the current
    // temperature when measured, and the mode — "off" always among them.
    private static IEnumerable<ApiChannel> ClimateChannels(ListEntitiesClimateResponse e)
    {
        var unit = e.TemperatureUnit == TemperatureUnit.Fahrenheit ? "°F" : "°C";
        if (!e.SupportsTwoPointTargetTemperature)
        {
            var decimals = DecimalsOf(e.VisualTargetTemperatureStep);
            yield return new ApiChannel(CapabilityIds.TemperatureSetpoint,
                WellKnownCapabilities.Number(CapabilityIds.TemperatureSetpoint, unit, Finite(e.VisualMinTemperature),
                    Finite(e.VisualMaxTemperature), Positive(e.VisualTargetTemperatureStep), writable: true), e.Key,
                m => m is ClimateStateResponse { MissingState: false } s && float.IsFinite(s.TargetTemperature)
                    ? Round(s.TargetTemperature, decimals) : null,
                v => CapabilityValue.AsNumber(v) is { } t
                    ? new ClimateCommandRequest { Key = e.Key, HasTargetTemperature = true, TargetTemperature = (float)t } : null);
        }

        if (e.SupportsCurrentTemperature)
        {
            var decimals = DecimalsOf(e.VisualCurrentTemperatureStep);
            yield return new ApiChannel(CapabilityIds.Temperature, WellKnownCapabilities.Temperature(), e.Key,
                m => m is ClimateStateResponse { MissingState: false } s && float.IsFinite(s.CurrentTemperature)
                    ? Round(s.CurrentTemperature, decimals) : null,
                null);
        }

        var supported = e.SupportedModes.Select(m => ModeName((int)m)).Where(m => m is not null).ToHashSet();
        supported.Add("off");
        var modes = EspHomeEntityMap.ClimateModeOrder.Where(supported.Contains).ToList();
        yield return new ApiChannel(CapabilityIds.HvacMode, WellKnownCapabilities.Enum(CapabilityIds.HvacMode, modes, writable: true), e.Key,
            m => m is ClimateStateResponse { MissingState: false } s ? ModeName((int)s.Mode) : null,
            v =>
            {
                var index = CapabilityValue.AsString(v) is { } name
                    ? IndexOf(EspHomeEntityMap.ClimateModeByApiValue, name.Trim().ToLowerInvariant()) : -1;
                return index < 0 ? null : new ClimateCommandRequest { Key = e.Key, HasMode = true, Mode = (ClimateMode)index };
            });
    }

    // Open/closed of a cover or valve the way ESPHome's MQTT side words it: moving counts as where it goes; fully
    // closed is closed; open, or any position of one that reports positions, is open; otherwise unknown.
    private static object? Opened(int operation, float position, bool supportsPosition) => operation switch
    {
        1 => true,  // opening
        2 => false, // closing
        _ when position == 0f => false,
        _ when position == 1f => true,
        _ when supportsPosition => true,
        _ => null,
    };

    private static string? ModeName(int value) =>
        value >= 0 && value < EspHomeEntityMap.ClimateModeByApiValue.Count ? EspHomeEntityMap.ClimateModeByApiValue[value] : null;

    private static int IndexOf(IReadOnlyList<string> list, string value)
    {
        for (var i = 0; i < list.Count; i++) if (list[i] == value) return i;
        return -1;
    }

    private static string Oid(string objectId, string name, DeviceInfoResponse info) => ObjectIdOf(objectId, name, info);

    private static string? Opt(string value) => string.IsNullOrEmpty(value) ? null : value;

    private static double? Finite(float value) => float.IsFinite(value) ? value : null;

    private static double? Positive(float value) => float.IsFinite(value) && value > 0f ? value : null;

    /// <summary>
    /// A float as the board would print it — to its accuracy, as the MQTT payload is — so 21.3 is 21.3 and not
    /// 21.299999237060547. Negative accuracy rounds to tens, hundreds.
    /// </summary>
    internal static double Round(float value, int decimals)
    {
        if (decimals >= 0) return Math.Round(value, Math.Min(decimals, 15));
        var scale = Math.Pow(10, -decimals);
        return Math.Round(value / scale) * scale;
    }

    /// <summary>Decimals a step implies (0.5 → 1, 0.01 → 2, 1 → 0); a missing step means one decimal.</summary>
    internal static int DecimalsOf(float step)
    {
        if (!float.IsFinite(step) || step <= 0) return 1;
        var decimals = 0;
        var s = (decimal)step;
        while (s != decimal.Truncate(s) && decimals < 6)
        {
            s *= 10;
            decimals++;
        }
        return decimals;
    }
}
