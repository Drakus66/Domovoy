// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

using Domovoy.Contracts.Capabilities;
using Domovoy.Contracts.Devices;
using Domovoy.Contracts.Firmware;

namespace Domovoy.ShellyPlugin;

/// <summary>Ответ <c>Shelly.GetDeviceInfo</c> (он же — содержимое <c>announce</c>), только нужное плагину.</summary>
internal sealed record ShellyDeviceInfo(
    string Id, string Mac, int Gen, string? Model, string? App, string? Version, string? Name);

/// <summary>Какой вид устройства Домового получается из компонента Shelly.</summary>
internal enum ShellyChannelKind { Switch, Cover, Light, Input, Meter, Sensors, Temperature }

/// <summary>
/// Одно устройство Домового поверх Shelly. Многоканальное реле (Plus 2PM, Pro 4PM) — несколько устройств:
/// у устройства capability уникальны, а «реле 1» и «реле 2» оба несут <c>on_off</c>. Датчики платы (H&amp;T,
/// Plus Add-on) собраны в одно устройство <see cref="ShellyChannelKind.Sensors"/>.
/// </summary>
internal sealed record ShellyChannel(
    string Key,
    ShellyChannelKind Kind,
    int ComponentId,
    Guid DeviceId,
    string Name,
    IReadOnlyList<Capability> Capabilities,
    IReadOnlyList<string> Components);

/// <summary>Вызов RPC, в который превращается команда Домового.</summary>
internal sealed record ShellyRpcCall(string Method, JsonObject Params);

/// <summary>
/// Чистая часть плагина: разбор ответов и уведомлений Shelly Gen2+ и сборка команд. Без сети — всё
/// проверяется тестами на образцах JSON. Протокол — по описанию RPC Gen2 (компоненты <c>switch:N</c>,
/// <c>cover:N</c>, <c>light:N</c>, <c>input:N</c>, <c>pm1:N</c>, <c>temperature:N</c>, <c>humidity:N</c>,
/// <c>devicepower:N</c>, <c>illuminance:N</c>, <c>sys</c>, <c>wifi</c>).
/// </summary>
internal static class ShellyCodec
{
    /// <summary>Источник устройств в реестре; от него же производные id.</summary>
    public const string AdapterSource = "Shelly";

    // Свои capability — с префиксом плагина, словаря ядра для них нет.
    public const string Voltage = "shelly:voltage";
    public const string Current = "shelly:current";
    public const string InputState = "shelly:input";
    public const string InputEvent = "shelly:event";
    public const string CoverState = "shelly:cover_state";
    public const string CoverAction = "shelly:cover_action";

    public static readonly IReadOnlyList<string> InputEvents =
        ["single_push", "double_push", "triple_push", "long_push", "btn_down", "btn_up"];

    public static readonly IReadOnlyList<string> CoverStates =
        ["open", "closed", "opening", "closing", "stopped", "calibrating"];

    public static readonly IReadOnlyList<string> CoverActions = ["open", "close", "stop"];

    /// <summary>Цель инвентаря прошивок (Ш1): <c>shelly:&lt;mac&gt;</c>.</summary>
    public static string FirmwareTargetId(string mac) => $"shelly:{FirmwareTargetIds.NormalizeMac(mac)}";

    // ---------------------------------------------------------------- device info

    /// <summary>
    /// Разбирает <c>Shelly.GetDeviceInfo</c>/<c>announce</c>. Gen1 (поля <c>gen</c> нет) и чужие сообщения в
    /// <c>…/announce</c> — <c>null</c>: у Gen1 другой протокол, плагин его не говорит.
    /// </summary>
    public static ShellyDeviceInfo? TryParseDeviceInfo(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object) return null;
        var id = Str(root, "id");
        var mac = Str(root, "mac");
        var gen = Int(root, "gen");
        if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(mac) || gen is null or < 2) return null;

        return new ShellyDeviceInfo(id, mac, gen.Value, Str(root, "model"), Str(root, "app"), Str(root, "ver"),
            Str(root, "name") is { Length: > 0 } name ? name : null);
    }

    /// <summary>Имя платы для людей: своё имя из настроек Shelly, иначе приложение и хвост MAC.</summary>
    public static string BaseName(ShellyDeviceInfo info) =>
        info.Name ?? $"Shelly {info.App ?? info.Model ?? "Gen" + info.Gen} {Tail(info.Mac)}";

    private static string Tail(string mac)
    {
        var hex = FirmwareTargetIds.NormalizeMac(mac).ToUpperInvariant();
        return hex.Length > 6 ? hex[^6..] : hex;
    }

    public static Guid DeviceIdFor(string mac, string channelKey) =>
        DeviceIdFactory.Derive(AdapterSource, $"{FirmwareTargetIds.NormalizeMac(mac)}:{channelKey}");

    // ---------------------------------------------------------------- channels

    /// <summary>
    /// Устройства Домового по полному статусу (<c>Shelly.GetStatus</c>). Порядок стабилен: по виду, затем
    /// по номеру компонента — от него зависят имена «реле 1», «реле 2».
    /// </summary>
    public static IReadOnlyList<ShellyChannel> BuildChannels(ShellyDeviceInfo info, JsonElement status)
    {
        var baseName = BaseName(info);
        var components = new List<(string Type, int Id, string Key, JsonElement Value)>();
        if (status.ValueKind == JsonValueKind.Object)
        {
            foreach (var prop in status.EnumerateObject())
            {
                if (TrySplitKey(prop.Name, out var type, out var cid))
                    components.Add((type, cid, prop.Name, prop.Value));
            }
        }

        var result = new List<ShellyChannel>();

        void AddKind(string type, ShellyChannelKind kind, string label, Func<JsonElement, IReadOnlyList<Capability>> caps,
            bool alwaysSuffix = false)
        {
            var ofType = components.Where(c => c.Type == type).OrderBy(c => c.Id).ToList();
            foreach (var c in ofType)
            {
                var capabilities = caps(c.Value);
                if (capabilities.Count == 0) continue;
                var name = ofType.Count > 1 || alwaysSuffix ? $"{baseName} · {label} {c.Id + 1}" : baseName;
                result.Add(new ShellyChannel(c.Key, kind, c.Id, DeviceIdFor(info.Mac, c.Key), name, capabilities, [c.Key]));
            }
        }

        AddKind("switch", ShellyChannelKind.Switch, "реле", SwitchCapabilities);
        AddKind("light", ShellyChannelKind.Light, "свет", LightCapabilities);
        AddKind("cover", ShellyChannelKind.Cover, "штора", CoverCapabilities);
        AddKind("pm1", ShellyChannelKind.Meter, "счётчик", MeterCapabilities);
        AddKind("input", ShellyChannelKind.Input, "вход", InputCapabilities, alwaysSuffix: true);

        // Датчики платы: первый компонент каждого типа — в общее устройство; лишние температуры (Add-on с
        // несколькими DS18B20) — отдельными устройствами, иначе capability `temperature` задвоилась бы.
        var sensorCaps = new List<Capability>();
        var sensorComponents = new List<string>();
        void TakeFirst(string type, Capability capability)
        {
            var first = components.Where(c => c.Type == type).OrderBy(c => c.Id).FirstOrDefault();
            if (first.Key is null) return;
            sensorCaps.Add(capability);
            sensorComponents.Add(first.Key);
        }

        TakeFirst("temperature", WellKnownCapabilities.Temperature());
        TakeFirst("humidity", WellKnownCapabilities.Humidity());
        TakeFirst("illuminance", WellKnownCapabilities.Number(CapabilityIds.Illuminance, "lux", 0, null));
        TakeFirst("devicepower", WellKnownCapabilities.Battery());
        if (sensorCaps.Count > 0)
        {
            const string key = "sensors";
            result.Add(new ShellyChannel(key, ShellyChannelKind.Sensors, 0, DeviceIdFor(info.Mac, key),
                result.Count == 0 ? baseName : $"{baseName} · датчики", sensorCaps, sensorComponents));
        }

        foreach (var extra in components.Where(c => c.Type == "temperature").OrderBy(c => c.Id).Skip(1))
        {
            result.Add(new ShellyChannel(extra.Key, ShellyChannelKind.Temperature, extra.Id,
                DeviceIdFor(info.Mac, extra.Key), $"{baseName} · температура {extra.Id + 1}",
                [WellKnownCapabilities.Temperature()], [extra.Key]));
        }

        return result;
    }

    private static IReadOnlyList<Capability> SwitchCapabilities(JsonElement s)
    {
        var caps = new List<Capability> { WellKnownCapabilities.OnOff() };
        AddMetering(caps, s);
        return caps;
    }

    private static IReadOnlyList<Capability> LightCapabilities(JsonElement s)
    {
        var caps = new List<Capability> { WellKnownCapabilities.OnOff() };
        if (Has(s, "brightness")) caps.Add(WellKnownCapabilities.Brightness());
        AddMetering(caps, s);
        return caps;
    }

    private static IReadOnlyList<Capability> CoverCapabilities(JsonElement s)
    {
        var caps = new List<Capability>
        {
            WellKnownCapabilities.Enum(CoverAction, CoverActions, writable: true),
            WellKnownCapabilities.Enum(CoverState, CoverStates, writable: false),
        };
        // Позиция есть только у откалиброванной шторы: без калибровки Shelly знает лишь «едет/стоит».
        if (Bool(s, "pos_control") == true || Number(s, "current_pos") is not null)
            caps.Insert(0, WellKnownCapabilities.Number(CapabilityIds.Position, "%", 0, 100, step: 1, writable: true));
        AddMetering(caps, s);
        return caps;
    }

    private static IReadOnlyList<Capability> MeterCapabilities(JsonElement s)
    {
        var caps = new List<Capability>();
        AddMetering(caps, s);
        return caps;
    }

    private static IReadOnlyList<Capability> InputCapabilities(JsonElement s)
    {
        if (!s.TryGetProperty("state", out var state)) return []; // аналоговый вход/счётчик — не в v1
        return state.ValueKind switch
        {
            JsonValueKind.True or JsonValueKind.False => [WellKnownCapabilities.Boolean(InputState, writable: false)],
            JsonValueKind.Null => [WellKnownCapabilities.Enum(InputEvent, InputEvents, writable: false)],
            _ => [],
        };
    }

    private static void AddMetering(List<Capability> caps, JsonElement s)
    {
        if (Has(s, "apower")) caps.Add(WellKnownCapabilities.Power());
        if (s.ValueKind == JsonValueKind.Object && s.TryGetProperty("aenergy", out var e) && Has(e, "total"))
            caps.Add(WellKnownCapabilities.Number(CapabilityIds.Energy, "kWh", 0, null));
        if (Has(s, "voltage")) caps.Add(WellKnownCapabilities.Number(Voltage, "V", 0, null));
        if (Has(s, "current")) caps.Add(WellKnownCapabilities.Number(Current, "A", 0, null));
    }

    // ---------------------------------------------------------------- state

    /// <summary>
    /// Значения capability из статуса одного компонента — полного или частичного (<c>NotifyStatus</c> шлёт
    /// только изменившиеся поля). Чего в фрагменте нет, того нет и в результате: прежнее значение не
    /// затирается.
    /// </summary>
    public static Dictionary<string, object?> MapComponent(string componentKey, JsonElement s)
    {
        var state = new Dictionary<string, object?>();
        if (s.ValueKind != JsonValueKind.Object || !TrySplitKey(componentKey, out var type, out _)) return state;

        switch (type)
        {
            case "switch":
            case "light":
                if (Bool(s, "output") is { } on) state[CapabilityIds.OnOff] = on;
                if (Number(s, "brightness") is { } b) state[CapabilityIds.Brightness] = Math.Round(b);
                MapMetering(state, s);
                break;
            case "cover":
                if (Number(s, "current_pos") is { } pos) state[CapabilityIds.Position] = Math.Round(pos);
                if (Str(s, "state") is { } cs && CoverStates.Contains(cs)) state[CoverState] = cs;
                MapMetering(state, s);
                break;
            case "pm1":
                MapMetering(state, s);
                break;
            case "input":
                if (Bool(s, "state") is { } input) state[InputState] = input;
                break;
            case "temperature":
                if (Number(s, "tC") is { } t) state[CapabilityIds.Temperature] = Math.Round(t, 1);
                break;
            case "humidity":
                if (Number(s, "rh") is { } rh) state[CapabilityIds.Humidity] = Math.Round(rh, 1);
                break;
            case "illuminance":
                if (Number(s, "lux") is { } lux) state[CapabilityIds.Illuminance] = Math.Round(lux);
                break;
            case "devicepower":
                if (s.TryGetProperty("battery", out var bat) && Number(bat, "percent") is { } pct)
                    state[CapabilityIds.Battery] = Math.Round(pct);
                break;
        }

        return state;
    }

    private static void MapMetering(Dictionary<string, object?> state, JsonElement s)
    {
        if (Number(s, "apower") is { } p) state[CapabilityIds.Power] = Math.Round(p, 1);
        // Shelly считает энергию в Вт·ч нарастающим итогом; учёт 3C ждёт кВт·ч.
        if (s.TryGetProperty("aenergy", out var e) && Number(e, "total") is { } wh)
            state[CapabilityIds.Energy] = Math.Round(wh / 1000.0, 4);
        if (Number(s, "voltage") is { } v) state[Voltage] = Math.Round(v, 1);
        if (Number(s, "current") is { } a) state[Current] = Math.Round(a, 3);
    }

    // ---------------------------------------------------------------- commands

    /// <summary>
    /// Команда Домового → вызовы RPC. Неизвестные и read-only capability молча пропускаются — как у адаптеров
    /// ядра: команда, не относящаяся к каналу, не ошибка.
    /// </summary>
    public static IReadOnlyList<ShellyRpcCall> EncodeCommand(ShellyChannel channel, IReadOnlyDictionary<string, object?> set)
    {
        var id = channel.ComponentId;
        var calls = new List<ShellyRpcCall>();

        switch (channel.Kind)
        {
            case ShellyChannelKind.Switch:
                if (set.TryGetValue(CapabilityIds.OnOff, out var on) && AsBool(on) is { } sw)
                    calls.Add(new ShellyRpcCall("Switch.Set", new JsonObject { ["id"] = id, ["on"] = sw }));
                break;

            case ShellyChannelKind.Light:
            {
                var p = new JsonObject { ["id"] = id };
                if (set.TryGetValue(CapabilityIds.OnOff, out var lo) && AsBool(lo) is { } lightOn) p["on"] = lightOn;
                if (set.TryGetValue(CapabilityIds.Brightness, out var br) && AsNumber(br) is { } brightness)
                    p["brightness"] = (int)Math.Clamp(Math.Round(brightness), 0, 100);
                if (p.Count > 1) calls.Add(new ShellyRpcCall("Light.Set", p));
                break;
            }

            case ShellyChannelKind.Cover:
                if (set.TryGetValue(CapabilityIds.Position, out var pos) && AsNumber(pos) is { } position)
                {
                    calls.Add(new ShellyRpcCall("Cover.GoToPosition",
                        new JsonObject { ["id"] = id, ["pos"] = (int)Math.Clamp(Math.Round(position), 0, 100) }));
                }
                else if (set.TryGetValue(CoverAction, out var act) && AsString(act) is { } action)
                {
                    var method = action switch
                    {
                        "open" => "Cover.Open",
                        "close" => "Cover.Close",
                        "stop" => "Cover.Stop",
                        _ => null,
                    };
                    if (method is not null) calls.Add(new ShellyRpcCall(method, new JsonObject { ["id"] = id }));
                }
                break;
        }

        return calls;
    }

    // ---------------------------------------------------------------- notifications

    /// <summary>
    /// События входов из <c>NotifyEvent</c>: (компонент, событие). Служебные события (<c>config_changed</c>,
    /// обновления прошивки) отдаются тоже — по ним плагин перечитывает статус.
    /// </summary>
    public static IEnumerable<(string Component, string Event)> ParseEvents(JsonElement parameters)
    {
        if (parameters.ValueKind != JsonValueKind.Object
            || !parameters.TryGetProperty("events", out var events)
            || events.ValueKind != JsonValueKind.Array) yield break;

        foreach (var e in events.EnumerateArray())
        {
            if (Str(e, "component") is { } component && Str(e, "event") is { } name)
                yield return (component, name);
        }
    }

    // ---------------------------------------------------------------- firmware

    /// <summary>Цель инвентаря прошивок (Ш1) по сведениям о плате и её статусу <c>sys</c>/<c>wifi</c>.</summary>
    public static FirmwareTargetV1 BuildFirmwareTarget(
        ShellyDeviceInfo info, JsonElement status, IReadOnlyList<Guid> deviceIds)
    {
        string? available = null;
        string? address = null;
        var sleepy = false;

        if (status.ValueKind == JsonValueKind.Object)
        {
            if (status.TryGetProperty("sys", out var sys))
            {
                if (sys.TryGetProperty("available_updates", out var updates)
                    && updates.ValueKind == JsonValueKind.Object
                    && updates.TryGetProperty("stable", out var stable))
                    available = Str(stable, "version");
                sleepy = Number(sys, "wakeup_period") is > 0;
            }

            if (status.TryGetProperty("wifi", out var wifi)) address = Str(wifi, "sta_ip");
            if (status.TryGetProperty("eth", out var eth)) address ??= Str(eth, "ip");
            sleepy |= status.EnumerateObject().Any(p => p.Name.StartsWith("devicepower:", StringComparison.Ordinal));
        }

        return new FirmwareTargetV1
        {
            TargetId = FirmwareTargetId(info.Mac),
            AdapterSource = AdapterSource,
            Name = BaseName(info),
            DeviceIds = deviceIds,
            Board = info.Model ?? info.App,
            InstalledVersion = info.Version,
            AvailableVersion = available,
            Address = address,
            UpdateMethod = FirmwareUpdateMethods.Ota,
            Sleepy = sleepy,
        };
    }

    // ---------------------------------------------------------------- helpers

    /// <summary><c>switch:0</c> → (<c>switch</c>, 0). <c>sys</c>, <c>wifi</c> и прочие без номера — false.</summary>
    public static bool TrySplitKey(string key, out string type, out int id)
    {
        var colon = key.IndexOf(':');
        if (colon > 0 && int.TryParse(key.AsSpan(colon + 1), NumberStyles.None, CultureInfo.InvariantCulture, out id))
        {
            type = key[..colon];
            return true;
        }

        type = key;
        id = -1;
        return false;
    }

    private static bool Has(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number;

    private static string? Str(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
            ? v.GetString()
            : null;

    private static int? Int(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.TryGetInt32(out var i) ? i : null;

    private static double? Number(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number
            ? v.GetDouble()
            : null;

    private static bool? Bool(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v)
            ? v.ValueKind switch { JsonValueKind.True => true, JsonValueKind.False => false, _ => null }
            : null;

    /// <summary>Значения команд приходят по шине как <see cref="JsonElement"/> — приводим к нужному типу.</summary>
    internal static bool? AsBool(object? value) => value switch
    {
        bool b => b,
        JsonElement { ValueKind: JsonValueKind.True } => true,
        JsonElement { ValueKind: JsonValueKind.False } => false,
        JsonElement { ValueKind: JsonValueKind.String } je => ParseBool(je.GetString()),
        string s => ParseBool(s),
        _ => null,
    };

    private static bool? ParseBool(string? s) => s?.Trim().ToLowerInvariant() switch
    {
        "true" or "on" or "1" => true,
        "false" or "off" or "0" => false,
        _ => null,
    };

    internal static double? AsNumber(object? value) => value switch
    {
        double d => d,
        int i => i,
        long l => l,
        float f => f,
        decimal m => (double)m,
        JsonElement { ValueKind: JsonValueKind.Number } je => je.GetDouble(),
        JsonElement { ValueKind: JsonValueKind.String } je when double.TryParse(je.GetString(), NumberStyles.Float,
            CultureInfo.InvariantCulture, out var parsed) => parsed,
        string s when double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed) => parsed,
        _ => null,
    };

    internal static string? AsString(object? value) => value switch
    {
        null => null,
        string s => s,
        JsonElement { ValueKind: JsonValueKind.String } je => je.GetString(),
        JsonElement je => je.ToString(),
        _ => value.ToString(),
    };
}

/// <summary>
/// Топики MQTT Shelly Gen2+: <c>&lt;префикс&gt;/online</c>, <c>&lt;префикс&gt;/events/rpc</c>,
/// <c>&lt;префикс&gt;/announce</c>, <c>shellies/announce</c>; запросы — в <c>&lt;префикс&gt;/rpc</c>, ответы —
/// в <c>&lt;src&gt;/rpc</c>. Префикс по умолчанию — id устройства, владелец может задать свой (до двух уровней
/// плагин находит сам).
/// </summary>
internal static class ShellyTopics
{
    public const string BroadcastCommand = "shellies/command";
    public const string BroadcastAnnounce = "shellies/announce";

    public static IReadOnlyList<string> Subscriptions(string rpcSource) =>
    [
        BroadcastAnnounce,
        "+/announce", "+/+/announce",
        "+/online", "+/+/online",
        "+/events/rpc", "+/+/events/rpc",
        $"{rpcSource}/rpc",
    ];

    public enum Kind { Unknown, Announce, Online, Events, RpcResponse }

    /// <summary>
    /// Вид топика и префикс устройства. Для <c>shellies/announce</c> префикс <c>null</c>: общий топик не
    /// говорит, под каким префиксом живёт плата.
    /// </summary>
    public static Kind Classify(string topic, string rpcSource, out string? prefix)
    {
        prefix = null;
        if (topic == $"{rpcSource}/rpc") return Kind.RpcResponse;
        if (topic == BroadcastAnnounce) return Kind.Announce;

        if (TryStrip(topic, "/announce", out prefix)) return Kind.Announce;
        if (TryStrip(topic, "/online", out prefix)) return Kind.Online;
        if (TryStrip(topic, "/events/rpc", out prefix)) return Kind.Events;
        prefix = null;
        return Kind.Unknown;
    }

    private static bool TryStrip(string topic, string suffix, out string? prefix)
    {
        prefix = topic.EndsWith(suffix, StringComparison.Ordinal) ? topic[..^suffix.Length] : null;
        return prefix is { Length: > 0 };
    }
}
