// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

using Domovoy.Contracts.Capabilities;

namespace Domovoy.Connectivity.Adapters;

/// <summary>
/// One decode/encode channel of an ESPHome entity — a single capability with its own MQTT state and/or
/// command topic. ESPHome's default (non-JSON) MQTT schema publishes each attribute on its own plain-payload
/// topic (a light's on/off and its brightness are separate topics), so a channel is the natural unit: decode
/// maps an inbound payload to a normalized value, encode maps a command value back to the wire payload.
/// </summary>
/// <param name="CapabilityId">Normalized capability id this channel carries (well-known or a custom esphome id).</param>
/// <param name="Capability">The capability descriptor (kind + range/unit/writable) advertised on discovery.</param>
/// <param name="StateTopic">Topic the device publishes this attribute on (null = command-only).</param>
/// <param name="CommandTopic">Topic commands are written to (null = read-only).</param>
/// <param name="Decode">Raw MQTT payload → normalized capability value (null to drop the sample).</param>
/// <param name="Encode">Normalized command value → raw MQTT payload (null = read-only).</param>
public sealed record EspChannel(
    string CapabilityId,
    Capability Capability,
    string? StateTopic,
    string? CommandTopic,
    Func<string, object?> Decode,
    Func<object?, string?>? Encode);

/// <summary>
/// One ESPHome entity parsed from an HA-MQTT-Discovery config message. Several entities of the same board
/// share one <see cref="DeviceKey"/> (from the config's <c>device.identifiers</c>), so the adapter groups them
/// into a single Domovoy device with the union of their channels — mirroring how a Native hub fronts many
/// devices as one.
/// </summary>
public sealed record EspHomeEntity(
    string DeviceKey,
    string DeviceName,
    string? Manufacturer,
    string? Model,
    string? AvailabilityTopic,
    string OnlinePayload,
    string OfflinePayload,
    IReadOnlyList<EspChannel> Channels)
{
    /// <summary>All identifiers of the discovery device block (Zigbee2MQTT's start with <c>zigbee2mqtt_</c>).</summary>
    public IReadOnlyList<string> Identifiers { get; init; } = [];

    /// <summary>Firmware version from the device block (<c>sw_version</c>/<c>sw</c>).</summary>
    public string? SwVersion { get; init; }

    /// <summary>The device this one is reached through (<c>via_device</c>) — an OpenMQTTGateway's BLE sensors.</summary>
    public string? ViaDevice { get; init; }

    /// <summary>MAC from the device block's <c>connections</c>.</summary>
    public string? Mac { get; init; }

    /// <summary>Publisher named in the <c>origin</c> block (Zigbee2MQTT sends one; ESPHome and OpenMQTTGateway do not).</summary>
    public string? OriginName { get; init; }

    /// <summary>An HA <c>update</c> entity: where the board reports its installed/latest firmware (Epic 4O inventory).</summary>
    public HaUpdateInfo? Update { get; init; }
}

/// <summary>Topics of an HA <c>update</c> entity; <see cref="Installable"/> when it takes an install command.</summary>
public sealed record HaUpdateInfo(string? StateTopic, string? LatestVersionTopic, bool Installable);

/// <summary>
/// Translates Home-Assistant-style MQTT Discovery (which ESPHome speaks natively via its <c>mqtt:</c>
/// component) to/from the Domovoy capability contract (roadmap Epic 2J). This is the ESPHome analogue of
/// <see cref="Zigbee2MqttCodec"/>: a component (<c>sensor</c>/<c>binary_sensor</c>/<c>switch</c>/<c>light</c>/
/// <c>number</c>/<c>select</c>/<c>lock</c>) plus its <c>device_class</c>/<c>unit</c> map onto a well-known
/// capability id, and scaling/payload conventions (ON/OFF, brightness 0..scale ↔ 0..100) are applied here so
/// the rest of the system only ever sees normalized values.
///
/// <para>Config keys are read with their HA abbreviations as a fallback (<c>stat_t</c> for <c>state_topic</c>,
/// …) so the codec is robust to both ESPHome's default long keys and abbreviated publishers.</para>
/// </summary>
public static class EspHomeCodec
{
    /// <summary>
    /// Parse one discovery config into an entity (device grouping + channels), or null if the payload is
    /// empty (a retained-config clear), malformed, or the component is not supported in v1.
    /// </summary>
    /// <param name="component">The discovery component from the topic (sensor/switch/light/number/…).</param>
    /// <param name="objectId">The object id from the topic — used as the custom capability id for entities
    /// that don't map onto a well-known id (an unknown sensor/number/select).</param>
    /// <param name="configJson">The retained config payload.</param>
    public static EspHomeEntity? TryBuildEntity(string component, string objectId, string configJson) =>
        ParseConfig(configJson) is { } cfg ? BuildEntity(component, objectId, cfg) : null;

    /// <summary>
    /// Parse a discovery message into its entities: one for a per-entity config, several for a device-based
    /// config (<c>homeassistant/device/&lt;id&gt;/config</c> — a <c>dev</c> block, an optional <c>o</c> block, options
    /// shared by all, and a <c>cmps</c> map of components, each with its platform in <c>p</c>).
    /// </summary>
    public static IReadOnlyList<EspHomeEntity> TryBuildEntities(string component, string objectId, string configJson)
    {
        if (ParseConfig(configJson) is not { } root) return [];
        if (!string.Equals(component, "device", StringComparison.OrdinalIgnoreCase))
            return BuildEntity(component, objectId, root) is { } single ? [single] : [];

        if ((root["cmps"] ?? root["components"]) is not JsonObject cmps) return [];

        var entities = new List<EspHomeEntity>();
        foreach (var (componentId, node) in cmps)
        {
            if (node is not JsonObject cmp) continue;
            var platform = AsString(cmp["p"] ?? cmp["platform"]);
            // A component with nothing but its platform is HA's "remove this one" — not an entity.
            if (string.IsNullOrWhiteSpace(platform) || cmp.Count == 1) continue;

            // Root options (state topic, availability, ~ …) are shared; the component's own keys win.
            var merged = new JsonObject();
            foreach (var (key, value) in root)
                if (key is not ("cmps" or "components")) merged[key] = value?.DeepClone();
            foreach (var (key, value) in cmp)
                if (key is not ("p" or "platform")) merged[key] = value?.DeepClone();
            ExpandBaseTopic(merged, AsString(merged["~"]));

            if (BuildEntity(platform, componentId, merged) is { } entity) entities.Add(entity);
        }
        return entities;
    }

    // Config JSON → object with the "~" base topic already expanded; null when empty (a retained clear) or malformed.
    private static JsonObject? ParseConfig(string configJson)
    {
        if (string.IsNullOrWhiteSpace(configJson)) return null;
        try
        {
            if (JsonNode.Parse(configJson) is not JsonObject cfg) return null;
            ExpandBaseTopic(cfg, AsString(cfg["~"]));
            return cfg;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string? AsString(JsonNode? node) =>
        node is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    /// <summary>
    /// HA's base topic: a topic value starting or ending with <c>~</c> has it replaced by the <c>~</c> option.
    /// Applies to every <c>*_topic</c> key, its <c>*_t</c> abbreviation, and <c>topic</c>/<c>t</c> inside the
    /// <c>availability</c> list.
    /// </summary>
    private static void ExpandBaseTopic(JsonObject obj, string? baseTopic)
    {
        if (string.IsNullOrEmpty(baseTopic)) return;
        foreach (var key in obj.Select(kv => kv.Key).ToList())
        {
            var node = obj[key];
            if (node is JsonArray arr)
            {
                foreach (var item in arr)
                    if (item is JsonObject nested) ExpandBaseTopic(nested, baseTopic);
                continue;
            }
            if (AsString(node) is not { } topic) continue;
            if (!(key.EndsWith("_topic", StringComparison.Ordinal) || key.EndsWith("_t", StringComparison.Ordinal) ||
                  key is "topic" or "t")) continue;
            if (topic.StartsWith('~')) obj[key] = baseTopic + topic[1..];
            else if (topic.EndsWith('~')) obj[key] = topic[..^1] + baseTopic;
        }
    }

    private static EspHomeEntity? BuildEntity(string component, string objectId, JsonObject node)
    {
        using var doc = JsonDocument.Parse(node.ToJsonString());
        var cfg = doc.RootElement;

        var device = ReadDevice(cfg, objectId);
        var entityName = Str(cfg, "name", "name") ?? objectId;
        var (availTopic, onlinePayload, offlinePayload) = ReadAvailability(cfg);
        var normalized = component.ToLowerInvariant();

        HaUpdateInfo? update = null;
        var channels = new List<EspChannel>();
        if (normalized == "update")
        {
            // Not a capability: the board's firmware versions go to the firmware inventory (Epic 4O).
            update = new HaUpdateInfo(
                Str(cfg, "state_topic", "stat_t"),
                Str(cfg, "latest_version_topic", "l_ver_t"),
                Installable: Str(cfg, "command_topic", "cmd_t") is not null);
            if (update.StateTopic is null && update.LatestVersionTopic is null) return null;
        }
        else
        {
            channels = BuildChannels(normalized, objectId, entityName, cfg);
            if (channels.Count == 0) return null;
            channels = ApplyValueTemplate(normalized, cfg, channels);
        }

        string? originName = null;
        if (TryProp(cfg, out var origin, "origin", "o") && origin.ValueKind == JsonValueKind.Object)
            originName = Str(origin, "name", "name");

        return new EspHomeEntity(
            device.Key, device.Name, device.Manufacturer, device.Model, availTopic, onlinePayload, offlinePayload, channels)
        {
            Identifiers = device.Identifiers,
            SwVersion = device.Sw,
            ViaDevice = device.Via,
            Mac = device.Mac,
            OriginName = originName,
            Update = update,
        };
    }

    // ── component → channels ─────────────────────────────────────────────────────────────────────

    private static List<EspChannel> BuildChannels(string component, string objectId, string entityName, JsonElement cfg)
    {
        var stateTopic = Str(cfg, "state_topic", "stat_t");
        var commandTopic = Str(cfg, "command_topic", "cmd_t");
        var deviceClass = Str(cfg, "device_class", "dev_cla");
        var unit = Str(cfg, "unit_of_measurement", "unit_of_meas");

        switch (component)
        {
            case "sensor":
            {
                var capId = MapSensorCapability(deviceClass, objectId);
                var cap = WellKnownCapabilities.Number(capId, unit, writable: false);
                return One(new EspChannel(capId, cap, stateTopic, null, DecodeDouble, null));
            }

            case "binary_sensor":
            {
                var capId = MapBinaryCapability(deviceClass, objectId);
                var on = Str(cfg, "payload_on", "pl_on") ?? "ON";
                var off = Str(cfg, "payload_off", "pl_off") ?? "OFF";
                var cap = WellKnownCapabilities.Boolean(capId, writable: false);
                return One(new EspChannel(capId, cap, stateTopic, null, p => DecodeBool(p, on, off), null));
            }

            case "switch":
            {
                var on = Str(cfg, "payload_on", "pl_on") ?? "ON";
                var off = Str(cfg, "payload_off", "pl_off") ?? "OFF";
                var cap = WellKnownCapabilities.OnOff(writable: commandTopic is not null);
                return One(new EspChannel(
                    CapabilityIds.OnOff, cap, stateTopic, commandTopic,
                    p => DecodeBool(p, on, off), commandTopic is null ? null : v => ToBool(v) ? on : off));
            }

            case "light":
                // JSON schema carries all attributes as one JSON payload on a single topic; the default
                // schema splits them across per-attribute topics.
                return string.Equals(Str(cfg, "schema", "schema"), "json", StringComparison.OrdinalIgnoreCase)
                    ? BuildJsonLightChannels(cfg, stateTopic, commandTopic)
                    : BuildLightChannels(cfg, stateTopic, commandTopic);

            case "cover":
                return BuildCoverChannels(cfg, stateTopic, commandTopic);

            case "climate":
                return BuildClimateChannels(cfg, unit);

            case "fan":
                return BuildFanChannels(cfg, stateTopic, commandTopic);

            case "number":
            {
                var capId = string.Equals(deviceClass, "temperature", StringComparison.OrdinalIgnoreCase)
                    ? CapabilityIds.TemperatureSetpoint
                    : Sanitize(objectId);
                var min = Num(cfg, "min", "min");
                var max = Num(cfg, "max", "max");
                var step = Num(cfg, "step", "step");
                var cap = WellKnownCapabilities.Number(capId, unit, min, max, step, writable: commandTopic is not null);
                return One(new EspChannel(
                    capId, cap, stateTopic, commandTopic, DecodeDouble,
                    commandTopic is null ? null : EncodeNumber));
            }

            case "select":
            {
                var options = StrArray(cfg, "options", "options");
                if (options.Count == 0) return new();
                var capId = Sanitize(objectId);
                var cap = WellKnownCapabilities.Enum(capId, options, writable: commandTopic is not null);
                return One(new EspChannel(
                    capId, cap, stateTopic, commandTopic,
                    p => string.IsNullOrEmpty(p) ? null : p,
                    commandTopic is null ? null : v => v?.ToString()));
            }

            case "lock":
            {
                var payloadLock = Str(cfg, "payload_lock", "pl_lock") ?? "LOCK";
                var payloadUnlock = Str(cfg, "payload_unlock", "pl_unlk") ?? "UNLOCK";
                var cap = WellKnownCapabilities.Lock(writable: commandTopic is not null);
                return One(new EspChannel(
                    CapabilityIds.Lock, cap, stateTopic, commandTopic,
                    DecodeLock, commandTopic is null ? null : v => ToBool(v) ? payloadLock : payloadUnlock));
            }

            case "valve":
                return BuildValveChannels(cfg, stateTopic, commandTopic);

            case "button":
            {
                // A momentary action: no state, the command publishes the press payload whatever the value.
                if (commandTopic is null) return new();
                var press = Str(cfg, "payload_press", "pl_prs") ?? "PRESS";
                var capId = Sanitize(objectId);
                var cap = new Capability(capId, CapabilityKind.Action,
                    new Dictionary<string, object?> { [CapabilityAttributeKeys.Writable] = true });
                return One(new EspChannel(capId, cap, null, commandTopic, _ => null, _ => press));
            }

            case "event":
            {
                // {"event_type": "single", …} on the state topic → an enum of the declared event types.
                var types = StrArray(cfg, "event_types", "evt_typ");
                if (stateTopic is null || types.Count == 0) return new();
                var capId = Sanitize(objectId);
                var cap = WellKnownCapabilities.Enum(capId, types, writable: false);
                return One(new EspChannel(capId, cap, stateTopic, null, DecodeEventType, null));
            }

            case "text":
            {
                var capId = Sanitize(objectId);
                var cap = WellKnownCapabilities.Text(capId, writable: commandTopic is not null);
                return One(new EspChannel(
                    capId, cap, stateTopic, commandTopic, p => p,
                    commandTopic is null ? null : v => v?.ToString() ?? ""));
            }

            default:
                // Unknown/unsupported component (e.g. camera, siren) → no channels.
                return new();
        }
    }

    // ESPHome default-schema light: on/off on command_topic, and (optionally) brightness on its own topic
    // scaled 0..brightness_scale (default 255) which we normalize to 0..100 like the Zigbee codec.
    private static List<EspChannel> BuildLightChannels(JsonElement cfg, string? stateTopic, string? commandTopic)
    {
        var channels = new List<EspChannel>();
        var on = Str(cfg, "payload_on", "pl_on") ?? "ON";
        var off = Str(cfg, "payload_off", "pl_off") ?? "OFF";

        var onOff = WellKnownCapabilities.OnOff(writable: commandTopic is not null);
        channels.Add(new EspChannel(
            CapabilityIds.OnOff, onOff, stateTopic, commandTopic,
            p => DecodeBool(p, on, off), commandTopic is null ? null : v => ToBool(v) ? on : off));

        var briState = Str(cfg, "brightness_state_topic", "bri_stat_t");
        var briCommand = Str(cfg, "brightness_command_topic", "bri_cmd_t");
        if (briState is not null || briCommand is not null)
        {
            var scale = Num(cfg, "brightness_scale", "bri_scl") ?? 255;
            var bri = WellKnownCapabilities.Brightness(writable: briCommand is not null);
            channels.Add(new EspChannel(
                CapabilityIds.Brightness, bri, briState, briCommand,
                p => DecodeScaled(p, scale),
                briCommand is null ? null : v => EncodeScaled(v, scale)));
        }

        return channels;
    }

    // JSON-schema light: one JSON payload ({state, brightness, …}) on the state/command topic. Each channel
    // decodes its own field from the shared payload and encodes a partial JSON command (the device merges it).
    private static List<EspChannel> BuildJsonLightChannels(JsonElement cfg, string? stateTopic, string? commandTopic)
    {
        var channels = new List<EspChannel>();

        var onOff = WellKnownCapabilities.OnOff(writable: commandTopic is not null);
        channels.Add(new EspChannel(
            CapabilityIds.OnOff, onOff, stateTopic, commandTopic,
            DecodeJsonState,
            commandTopic is null ? null : v => ToBool(v) ? "{\"state\":\"ON\"}" : "{\"state\":\"OFF\"}"));

        if (Flag(cfg, "brightness", "bri"))
        {
            var scale = Num(cfg, "brightness_scale", "bri_scl") ?? 255;
            var bri = WellKnownCapabilities.Brightness(writable: commandTopic is not null);
            channels.Add(new EspChannel(
                CapabilityIds.Brightness, bri, stateTopic, commandTopic,
                p => DecodeJsonBrightness(p, scale),
                commandTopic is null ? null : v => EncodeJsonBrightness(v, scale)));
        }

        return channels;
    }

    // Cover (blind/garage/gate): open/close as on_off (on = open), plus an optional 0..100 position channel.
    // Stop and tilt are out of v1 scope.
    private static List<EspChannel> BuildCoverChannels(JsonElement cfg, string? stateTopic, string? commandTopic)
    {
        var channels = new List<EspChannel>();

        var stateOpen = Str(cfg, "state_open", "stat_open") ?? "open";
        var stateClosed = Str(cfg, "state_closed", "stat_clsd") ?? "closed";
        var payloadOpen = Str(cfg, "payload_open", "pl_open") ?? "OPEN";
        var payloadClose = Str(cfg, "payload_close", "pl_cls") ?? "CLOSE";

        var onOff = WellKnownCapabilities.OnOff(writable: commandTopic is not null);
        channels.Add(new EspChannel(
            CapabilityIds.OnOff, onOff, stateTopic, commandTopic,
            p => DecodeCoverState(p, stateOpen, stateClosed),
            commandTopic is null ? null : v => ToBool(v) ? payloadOpen : payloadClose));

        var posState = Str(cfg, "position_topic", "pos_t");
        var posCommand = Str(cfg, "set_position_topic", "set_pos_t");
        if (posState is not null || posCommand is not null)
        {
            var pos = WellKnownCapabilities.Number(CapabilityIds.Position, "%", 0, 100, 1, writable: posCommand is not null);
            channels.Add(new EspChannel(
                CapabilityIds.Position, pos, posState, posCommand, DecodeDouble,
                posCommand is null ? null : EncodeNumber));
        }

        return channels;
    }

    // Valve: with reports_position — a 0..100 opening on the `valve` capability (open = 100); without — open/closed
    // as on_off (on = open), like a cover. The state may be plain ("open"/"closed"/a number) or JSON {state, position}.
    private static List<EspChannel> BuildValveChannels(JsonElement cfg, string? stateTopic, string? commandTopic)
    {
        var stateOpen = Str(cfg, "state_open", "stat_open") ?? "open";
        var stateClosed = Str(cfg, "state_closed", "stat_clsd") ?? "closed";

        if (Flag(cfg, "reports_position", "pos"))
        {
            var openAt = Num(cfg, "position_open", "pos_open") ?? 100;
            var closedAt = Num(cfg, "position_closed", "pos_clsd") ?? 0;
            var cap = WellKnownCapabilities.Number(CapabilityIds.Valve, "%", 0, 100, 1, writable: commandTopic is not null);
            return One(new EspChannel(
                CapabilityIds.Valve, cap, stateTopic, commandTopic,
                p => DecodeValvePosition(p, openAt, closedAt, stateOpen, stateClosed),
                commandTopic is null ? null : v => EncodeValvePosition(v, openAt, closedAt)));
        }

        var payloadOpen = Str(cfg, "payload_open", "pl_open") ?? "OPEN";
        var payloadClose = Str(cfg, "payload_close", "pl_cls") ?? "CLOSE";
        var onOff = WellKnownCapabilities.OnOff(writable: commandTopic is not null);
        return One(new EspChannel(
            CapabilityIds.OnOff, onOff, stateTopic, commandTopic,
            p => DecodeCoverState(JsonField(p, "state") ?? p, stateOpen, stateClosed),
            commandTopic is null ? null : v => ToBool(v) ? payloadOpen : payloadClose));
    }

    // Climate (thermostat): a writable temperature_setpoint, a read current-temperature, and an hvac mode enum.
    private static List<EspChannel> BuildClimateChannels(JsonElement cfg, string? unit)
    {
        var channels = new List<EspChannel>();

        var tempCommand = Str(cfg, "temperature_command_topic", "temp_cmd_t");
        var tempState = Str(cfg, "temperature_state_topic", "temp_stat_t");
        if (tempCommand is not null || tempState is not null)
        {
            var min = Num(cfg, "min_temp", "min_temp");
            var max = Num(cfg, "max_temp", "max_temp");
            var step = Num(cfg, "temp_step", "temp_step");
            var sp = WellKnownCapabilities.Number(
                CapabilityIds.TemperatureSetpoint, unit ?? "°C", min, max, step, writable: tempCommand is not null);
            channels.Add(new EspChannel(
                CapabilityIds.TemperatureSetpoint, sp, tempState, tempCommand, DecodeDouble,
                tempCommand is null ? null : EncodeNumber));
        }

        var currentTemp = Str(cfg, "current_temperature_topic", "curr_temp_t");
        if (currentTemp is not null)
            channels.Add(new EspChannel(
                CapabilityIds.Temperature, WellKnownCapabilities.Temperature(), currentTemp, null, DecodeDouble, null));

        var modeCommand = Str(cfg, "mode_command_topic", "mode_cmd_t");
        var modeState = Str(cfg, "mode_state_topic", "mode_stat_t");
        if (modeCommand is not null || modeState is not null)
        {
            var modes = StrArray(cfg, "modes", "modes");
            if (modes.Count == 0) modes = new[] { "off", "heat", "cool", "auto" };
            var cap = WellKnownCapabilities.Enum(CapabilityIds.HvacMode, modes, writable: modeCommand is not null);
            channels.Add(new EspChannel(
                CapabilityIds.HvacMode, cap, modeState, modeCommand,
                p => string.IsNullOrEmpty(p) ? null : p,
                modeCommand is null ? null : v => v?.ToString()));
        }

        return channels;
    }

    // Fan: on/off plus an optional 0..100 speed (percentage) channel. Presets/oscillation are out of v1 scope.
    private static List<EspChannel> BuildFanChannels(JsonElement cfg, string? stateTopic, string? commandTopic)
    {
        var channels = new List<EspChannel>();

        var on = Str(cfg, "payload_on", "pl_on") ?? "ON";
        var off = Str(cfg, "payload_off", "pl_off") ?? "OFF";
        var onOff = WellKnownCapabilities.OnOff(writable: commandTopic is not null);
        channels.Add(new EspChannel(
            CapabilityIds.OnOff, onOff, stateTopic, commandTopic,
            p => DecodeBool(p, on, off), commandTopic is null ? null : v => ToBool(v) ? on : off));

        var pctState = Str(cfg, "percentage_state_topic", "pct_stat_t");
        var pctCommand = Str(cfg, "percentage_command_topic", "pct_cmd_t");
        if (pctState is not null || pctCommand is not null)
        {
            var speed = WellKnownCapabilities.Number(CapabilityIds.FanSpeed, "%", 0, 100, 1, writable: pctCommand is not null);
            channels.Add(new EspChannel(
                CapabilityIds.FanSpeed, speed, pctState, pctCommand, DecodeDouble,
                pctCommand is null ? null : EncodeNumber));
        }

        return channels;
    }

    // ── capability id mapping ────────────────────────────────────────────────────────────────────

    private static string MapSensorCapability(string? deviceClass, string objectId) =>
        (deviceClass?.ToLowerInvariant()) switch
        {
            "temperature" => CapabilityIds.Temperature,
            "humidity" => CapabilityIds.Humidity,
            "carbon_dioxide" => CapabilityIds.Co2,
            "illuminance" => CapabilityIds.Illuminance,
            "power" => CapabilityIds.Power,
            "energy" => CapabilityIds.Energy,
            "battery" => CapabilityIds.Battery,
            _ => Sanitize(objectId),
        };

    private static string MapBinaryCapability(string? deviceClass, string objectId) =>
        (deviceClass?.ToLowerInvariant()) switch
        {
            "motion" or "occupancy" or "presence" => CapabilityIds.Occupancy,
            "door" or "window" or "opening" or "garage_door" => CapabilityIds.Contact,
            _ => Sanitize(objectId),
        };

    // ── device + availability ────────────────────────────────────────────────────────────────────

    private sealed record DeviceBlock(
        string Key, string Name, string? Manufacturer, string? Model, string? Sw, string? Via, string? Mac,
        IReadOnlyList<string> Identifiers);

    private static DeviceBlock ReadDevice(JsonElement cfg, string objectId)
    {
        string? key = null, name = null, manufacturer = null, model = null, sw = null, via = null, mac = null;
        IReadOnlyList<string> identifiers = [];

        if (TryProp(cfg, out var dev, "device", "dev") && dev.ValueKind == JsonValueKind.Object)
        {
            key = FirstIdentifier(dev);
            identifiers = TryProp(dev, out var ids, "identifiers", "ids") && ids.ValueKind == JsonValueKind.String
                ? [ids.GetString()!]
                : StrArray(dev, "identifiers", "ids");
            name = Str(dev, "name", "name");
            manufacturer = Str(dev, "manufacturer", "mf");
            model = Str(dev, "model", "mdl");
            sw = Str(dev, "sw_version", "sw");
            via = Str(dev, "via_device", "via_device");
            mac = ConnectionMac(dev);
        }

        // Fallbacks so a board with a minimal device block still groups deterministically.
        key ??= Str(cfg, "unique_id", "uniq_id") ?? objectId;
        name ??= key;
        return new DeviceBlock(key, name, manufacturer, model, sw, via, mac, identifiers);
    }

    // connections: [["mac","aa:bb:…"], …] → the MAC, if one is listed.
    private static string? ConnectionMac(JsonElement dev)
    {
        if (!TryProp(dev, out var conns, "connections", "cns") || conns.ValueKind != JsonValueKind.Array) return null;
        foreach (var pair in conns.EnumerateArray())
            if (pair.ValueKind == JsonValueKind.Array && pair.GetArrayLength() >= 2 &&
                string.Equals(pair[0].GetString(), "mac", StringComparison.OrdinalIgnoreCase))
                return pair[1].GetString();
        return null;
    }

    private static string? FirstIdentifier(JsonElement dev)
    {
        if (TryProp(dev, out var ids, "identifiers", "ids"))
        {
            if (ids.ValueKind == JsonValueKind.String) return ids.GetString();
            if (ids.ValueKind == JsonValueKind.Array)
                foreach (var i in ids.EnumerateArray())
                    if (i.ValueKind == JsonValueKind.String) return i.GetString();
        }

        // connections: [["mac","AA:BB:.."]] — use the first value as a stable hardware id.
        if (TryProp(dev, out var conns, "connections", "cns") && conns.ValueKind == JsonValueKind.Array)
            foreach (var pair in conns.EnumerateArray())
                if (pair.ValueKind == JsonValueKind.Array && pair.GetArrayLength() >= 2)
                    return pair[1].GetString();

        return null;
    }

    private static (string? Topic, string Online, string Offline) ReadAvailability(JsonElement cfg)
    {
        var topic = Str(cfg, "availability_topic", "avty_t");
        var online = Str(cfg, "payload_available", "pl_avail") ?? "online";
        var offline = Str(cfg, "payload_not_available", "pl_not_avail") ?? "offline";

        if (topic is null && TryProp(cfg, out var avail, "availability", "avty") && avail.ValueKind == JsonValueKind.Array)
        {
            foreach (var a in avail.EnumerateArray())
            {
                if (a.ValueKind != JsonValueKind.Object) continue;
                topic = Str(a, "topic", "t");
                online = Str(a, "payload_available", "pl_avail") ?? online;
                offline = Str(a, "payload_not_available", "pl_not_avail") ?? offline;
                if (topic is not null) break;
            }
        }

        return (topic, online, offline);
    }

    // ── value transforms ─────────────────────────────────────────────────────────────────────────

    private static object? DecodeDouble(string payload) =>
        // ESPHome publishes "nan" for an unavailable sensor (and double.TryParse accepts "nan"/"inf") —
        // drop those instead of emitting a bogus reading.
        double.TryParse(payload, NumberStyles.Any, CultureInfo.InvariantCulture, out var d) && double.IsFinite(d)
            ? d : null;

    private static object? DecodeBool(string payload, string on, string off)
    {
        var p = payload.Trim();
        if (string.Equals(p, on, StringComparison.OrdinalIgnoreCase)) return true;
        if (string.Equals(p, off, StringComparison.OrdinalIgnoreCase)) return false;
        return ParseBoolish(p);
    }

    private static object? DecodeLock(string payload)
    {
        var p = payload.Trim();
        return p.ToUpperInvariant() switch
        {
            "LOCK" or "LOCKED" or "TRUE" or "ON" => true,
            "UNLOCK" or "UNLOCKED" or "FALSE" or "OFF" => false,
            _ => null,
        };
    }

    // Cover state → on_off (on = open). Opening/closing transients follow their destination.
    private static object? DecodeCoverState(string payload, string open, string closed)
    {
        var p = payload.Trim();
        if (string.Equals(p, open, StringComparison.OrdinalIgnoreCase)) return true;
        if (string.Equals(p, closed, StringComparison.OrdinalIgnoreCase)) return false;
        return p.ToUpperInvariant() switch
        {
            "OPEN" or "OPENING" => true,
            "CLOSED" or "CLOSING" => false,
            _ => ParseBoolish(p),
        };
    }

    // Event entity: {"event_type": "double", …} → the event type.
    private static object? DecodeEventType(string payload) => JsonField(payload, "event_type");

    // Valve position: a number, a JSON {position, state}, or a bare open/closed state → 0..100 (open = 100).
    private static object? DecodeValvePosition(string payload, double openAt, double closedAt, string open, string closed)
    {
        var raw = JsonField(payload, "position") ?? JsonField(payload, "state") ?? payload.Trim();
        if (double.TryParse(raw, NumberStyles.Any, CultureInfo.InvariantCulture, out var pos) && double.IsFinite(pos))
            return openAt == closedAt ? null : (int)Math.Round(Clamp((pos - closedAt) / (openAt - closedAt) * 100.0, 0, 100));
        return DecodeCoverState(raw, open, closed) switch
        {
            true => 100,
            false => 0,
            _ => null,
        };
    }

    private static string EncodeValvePosition(object? v, double openAt, double closedAt) =>
        Math.Round(closedAt + Clamp(ToDouble(v), 0, 100) / 100.0 * (openAt - closedAt)).ToString(CultureInfo.InvariantCulture);

    /// <summary>A string/number field of a JSON-object payload, or null when the payload is not such an object.</summary>
    // ── value_template ───────────────────────────────────────────────────────────────────────────

    // Components whose value_template reads the state topic (others have per-attribute *_template keys).
    private static readonly HashSet<string> ValueTemplateComponents =
        ["sensor", "binary_sensor", "switch", "number", "select", "text", "lock", "valve", "cover"];

    // "{{ value_json.tempc | is_defined }}", "{{ value_json['a'].b }}", "{{ value_json.list[0] }}" — the path part.
    private static readonly System.Text.RegularExpressions.Regex JsonPathTemplate = new(
        @"^\{\{\s*value_json(?<path>(?:\.[A-Za-z_][A-Za-z0-9_]*|\[\s*'[^']*'\s*\]|\[\s*""[^""]*""\s*\]|\[\s*\d+\s*\])+)\s*(?:\|[^}]*)?\}\}$",
        System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    private static readonly System.Text.RegularExpressions.Regex PathSegment = new(
        @"\.(?<name>[A-Za-z_][A-Za-z0-9_]*)|\[\s*'(?<name>[^']*)'\s*\]|\[\s*""(?<name>[^""]*)""\s*\]|\[\s*(?<index>\d+)\s*\]",
        System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    /// <summary>
    /// HA's <c>value_template</c> for the common case — picking a field out of a JSON payload
    /// (<c>{{ value_json.tempc }}</c>, filters after <c>|</c> ignored; OpenMQTTGateway sends all of a BLE sensor's
    /// readings as one JSON on one topic). <c>{{ value }}</c> is the payload itself. Anything else (conditionals,
    /// arithmetic) is not evaluated: the payload goes to the decoder as is, as before.
    /// </summary>
    public static Func<string, string?>? ParseValueTemplate(string? template)
    {
        if (string.IsNullOrWhiteSpace(template)) return null;
        var t = template.Trim();
        if (System.Text.RegularExpressions.Regex.IsMatch(t, @"^\{\{\s*value\s*(?:\|[^}]*)?\}\}$")) return null;

        var m = JsonPathTemplate.Match(t);
        if (!m.Success) return null;
        var path = PathSegment.Matches(m.Groups["path"].Value)
            .Select(s => s.Groups["index"].Success ? (object)int.Parse(s.Groups["index"].Value, CultureInfo.InvariantCulture) : s.Groups["name"].Value)
            .ToList();

        return payload =>
        {
            JsonNode? node;
            try { node = JsonNode.Parse(payload); }
            catch (JsonException) { return null; }
            foreach (var seg in path)
            {
                node = seg switch
                {
                    string name when node is JsonObject o => o[name],
                    int i when node is JsonArray a && i < a.Count => a[i],
                    _ => null,
                };
                if (node is null) return null; // the field is absent from this message
            }
            return node is JsonValue v && v.TryGetValue<string>(out var s) ? s : node.ToJsonString();
        };
    }

    private static List<EspChannel> ApplyValueTemplate(string component, JsonElement cfg, List<EspChannel> channels)
    {
        if (!ValueTemplateComponents.Contains(component)) return channels;
        if (ParseValueTemplate(Str(cfg, "value_template", "val_tpl")) is not { } extract) return channels;
        var stateTopic = Str(cfg, "state_topic", "stat_t");
        return channels
            .Select(c => c.StateTopic is not null && c.StateTopic == stateTopic
                ? c with { Decode = p => extract(p) is { } v ? c.Decode(v) : null }
                : c)
            .ToList();
    }

    internal static string? JsonField(string payload, string field)
    {
        if (string.IsNullOrWhiteSpace(payload) || payload.TrimStart()[0] != '{') return null;
        try
        {
            using var d = JsonDocument.Parse(payload);
            if (d.RootElement.ValueKind != JsonValueKind.Object || !d.RootElement.TryGetProperty(field, out var f)) return null;
            return f.ValueKind switch
            {
                JsonValueKind.String => f.GetString(),
                JsonValueKind.Number => f.GetRawText(),
                _ => null,
            };
        }
        catch (JsonException) { return null; }
    }

    // JSON-schema light: pull the "state" field (ON/OFF) out of the shared JSON payload.
    private static object? DecodeJsonState(string payload)
    {
        try
        {
            using var d = JsonDocument.Parse(payload);
            if (d.RootElement.ValueKind == JsonValueKind.Object &&
                d.RootElement.TryGetProperty("state", out var s) && s.ValueKind == JsonValueKind.String)
                return DecodeBool(s.GetString() ?? "", "ON", "OFF");
        }
        catch (JsonException) { }
        return null;
    }

    // JSON-schema light: pull "brightness" (0..scale) out of the shared JSON payload, normalized to 0..100.
    private static object? DecodeJsonBrightness(string payload, double scale)
    {
        try
        {
            using var d = JsonDocument.Parse(payload);
            if (d.RootElement.ValueKind == JsonValueKind.Object &&
                d.RootElement.TryGetProperty("brightness", out var b) &&
                b.ValueKind == JsonValueKind.Number && b.TryGetDouble(out var raw) && scale > 0)
                return (int)Math.Round(Clamp(raw, 0, scale) / scale * 100.0);
        }
        catch (JsonException) { }
        return null;
    }

    // JSON-schema light brightness command: a partial JSON object (state ON implied by a non-zero brightness).
    private static string EncodeJsonBrightness(object? v, double scale)
    {
        var scaled = (int)Math.Round(Clamp(ToDouble(v), 0, 100) / 100.0 * scale);
        return $"{{\"state\":\"ON\",\"brightness\":{scaled.ToString(CultureInfo.InvariantCulture)}}}";
    }

    private static object? DecodeScaled(string payload, double scale) =>
        double.TryParse(payload, NumberStyles.Any, CultureInfo.InvariantCulture, out var raw) && double.IsFinite(raw) && scale > 0
            ? (object)(int)Math.Round(Clamp(raw, 0, scale) / scale * 100.0)
            : null;

    private static string EncodeScaled(object? v, double scale) =>
        ((int)Math.Round(Clamp(ToDouble(v), 0, 100) / 100.0 * scale)).ToString(CultureInfo.InvariantCulture);

    private static string EncodeNumber(object? v) => ToDouble(v).ToString(CultureInfo.InvariantCulture);

    private static object? ParseBoolish(string? s) => s?.ToUpperInvariant() switch
    {
        "ON" or "TRUE" or "OPEN" or "DETECTED" or "YES" or "1" => true,
        "OFF" or "FALSE" or "CLOSED" or "CLEAR" or "NO" or "0" => false,
        _ => null,
    };

    private static bool ToBool(object? v) => v switch
    {
        bool b => b,
        string s => s.Equals("ON", StringComparison.OrdinalIgnoreCase)
                    || s.Equals("TRUE", StringComparison.OrdinalIgnoreCase)
                    || s.Equals("LOCK", StringComparison.OrdinalIgnoreCase),
        double d => d != 0,
        int i => i != 0,
        _ => false,
    };

    private static double ToDouble(object? v) => v switch
    {
        double d => d,
        float f => f,
        int i => i,
        long l => l,
        string s when double.TryParse(s, NumberStyles.Any, CultureInfo.InvariantCulture, out var r) => r,
        _ => 0,
    };

    private static double Clamp(double value, double lo, double hi) => Math.Max(lo, Math.Min(hi, value));

    // ── json helpers (long key, then HA abbreviation) ────────────────────────────────────────────

    private static bool TryProp(JsonElement obj, out JsonElement value, string key, string abbrev)
    {
        if (obj.TryGetProperty(key, out value)) return true;
        if (!string.Equals(key, abbrev, StringComparison.Ordinal) && obj.TryGetProperty(abbrev, out value)) return true;
        value = default;
        return false;
    }

    private static string? Str(JsonElement obj, string key, string abbrev) =>
        TryProp(obj, out var v, key, abbrev) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static double? Num(JsonElement obj, string key, string abbrev) =>
        TryProp(obj, out var v, key, abbrev) && v.ValueKind == JsonValueKind.Number && v.TryGetDouble(out var d) ? d : null;

    // A boolean-ish config flag: JSON true, or a "true"/"1" string (publishers vary).
    private static bool Flag(JsonElement obj, string key, string abbrev)
    {
        if (!TryProp(obj, out var v, key, abbrev)) return false;
        return v.ValueKind == JsonValueKind.True
            || (v.ValueKind == JsonValueKind.String && bool.TryParse(v.GetString(), out var b) && b)
            || (v.ValueKind == JsonValueKind.Number && v.TryGetDouble(out var d) && d != 0);
    }

    private static IReadOnlyList<string> StrArray(JsonElement obj, string key, string abbrev)
    {
        if (!TryProp(obj, out var v, key, abbrev) || v.ValueKind != JsonValueKind.Array) return Array.Empty<string>();
        var list = new List<string>();
        foreach (var item in v.EnumerateArray())
            if (item.ValueKind == JsonValueKind.String && item.GetString() is { } s) list.Add(s);
        return list;
    }

    private static List<EspChannel> One(EspChannel channel) => new() { channel };

    // Custom capability id from an object id: lowercase, non-alphanumerics collapsed to underscores.
    private static string Sanitize(string raw)
    {
        var sb = new StringBuilder(raw.Length);
        foreach (var c in raw.ToLowerInvariant())
            sb.Append(char.IsLetterOrDigit(c) ? c : '_');
        var s = sb.ToString().Trim('_');
        return string.IsNullOrEmpty(s) ? "value" : s;
    }
}
