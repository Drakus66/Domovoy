// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

using System.Text.Json;

using Domovoy.Access;
using Domovoy.AssistantService.Configuration;
using Domovoy.AssistantService.Gateway;
using Domovoy.AssistantService.Resolution;
using Domovoy.Contracts.Capabilities;
using Domovoy.Contracts.Devices;

using Microsoft.Extensions.Options;

namespace Domovoy.AssistantService.Tools;

/// <summary>What every tool works with — one injectable bundle instead of five constructor arguments.</summary>
public sealed class ToolKit
{
    public ToolKit(HouseCache house, IHouseApi api, SiteClock clock, ICommandSink commands, IOptions<AssistantOptions> options)
    {
        House = house;
        Api = api;
        Clock = clock;
        Commands = commands;
        Options = options.Value;
    }

    public HouseCache House { get; }
    public IHouseApi Api { get; }
    public SiteClock Clock { get; }
    public ICommandSink Commands { get; }
    public AssistantOptions Options { get; }

    public AnswerWriter Writer() => new(Options.AnswerBudgetChars);

    /// <summary>The fresh house as <paramref name="caller"/> may see it — what every tool resolves against.</summary>
    public async Task<HouseSnapshot> HouseForAsync(Caller caller, CancellationToken ct) =>
        (await House.GetFreshAsync(ct)).For(caller);

    /// <summary>Capabilities worth showing in a one-line summary, in this order.</summary>
    private static readonly string[] KeyCapabilities =
    {
        CapabilityIds.OnOff, CapabilityIds.Brightness, CapabilityIds.Temperature, CapabilityIds.TemperatureSetpoint,
        CapabilityIds.Humidity, CapabilityIds.Co2, CapabilityIds.Position, CapabilityIds.Lock, CapabilityIds.Contact,
        CapabilityIds.Occupancy, CapabilityIds.Presence, CapabilityIds.HvacMode, CapabilityIds.Valve, CapabilityIds.Power,
    };

    /// <summary>"вкл, яркость 40 %" — the state that matters, at most <paramref name="max"/> values.</summary>
    public static string KeyState(DeviceDto device, int max = 3)
    {
        var parts = new List<string>();
        foreach (var id in KeyCapabilities)
        {
            if (parts.Count >= max) break;
            if (!device.TryGetState(id, out var value)) continue;
            var unit = device.Capability(id)?.Unit;
            var text = Values.Format(id, value, unit);
            parts.Add(id is CapabilityIds.OnOff or CapabilityIds.Lock or CapabilityIds.Contact
                          or CapabilityIds.Occupancy or CapabilityIds.Presence
                ? text
                : $"{Vocabulary.CapabilityLabel(id)} {text}");
        }

        if (!device.IsOnline) parts.Add("не на связи");
        return parts.Count == 0 ? "нет данных" : string.Join(", ", parts);
    }

    /// <summary>"Свет над столом — свет, Дом / Кухня".</summary>
    public static string Label(DeviceDto device, HouseSnapshot house) =>
        $"{HouseSnapshot.DisplayName(device)} — {Vocabulary.ArchetypeLabel(device.EffectiveArchetype)}, {house.ZonePath(device.ZoneId)}";

    /// <summary>True when the device is a person's presence device and says they are home.</summary>
    public static bool IsPersonHome(DeviceDto device) =>
        string.Equals(device.EffectiveArchetype, DeviceArchetypes.Person, StringComparison.OrdinalIgnoreCase)
        && device.TryGetState(CapabilityIds.Presence, out var v) && CapabilityValue.AsBool(v) == true;
}
