// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

using Domovoy.Access;
using Domovoy.AssistantService.Gateway;
using Domovoy.AssistantService.Resolution;
using Domovoy.Contracts.Security;

namespace Domovoy.AssistantService.Tools.Read;

/// <summary>
/// "Почему включился котёл?" answered from the journal without any model: the latest changes of the device
/// with what caused each — a rule, a scene and who started it, a block, a person, the assistant, or the
/// device itself.
/// </summary>
public sealed class ExplainTool : HouseToolBase
{
    private const int MaxChanges = 3;
    private static readonly TimeSpan Lookback = TimeSpan.FromDays(7);

    private readonly ToolKit _kit;

    public ExplainTool(ToolKit kit) => _kit = kit;

    public override string Name => "explain";
    public override string Title => "Почему";
    public override string Description =>
        "Объясняет последние изменения устройства по журналу дома: что изменилось, когда и что стало причиной " +
        "(правило, сцена и кто её запустил, блок, человек, ассистент, само устройство). Для вопросов " +
        "\"почему включился котёл\", \"кто открыл ворота\".";
    public override bool ReadsOnly => true;
    protected override string SchemaJson => $$"""
        {
          "type": "object",
          "properties": {
            "target": {{TargetSchema}},
            "capability": { "type": "string", "description": "Какое свойство объяснять, например on_off; по умолчанию любые" }
          },
          "required": ["target"]
        }
        """;

    public override bool IsAvailableTo(Caller caller) => caller.Has(WellKnownPermissions.ActivityView);

    public override async Task<ToolAnswer> InvokeAsync(ToolCall call, CancellationToken ct)
    {
        var house = await _kit.HouseForAsync(call.Caller, ct);
        var resolution = Resolver.Resolve(call.Args.Target(), house, call.Caller);
        if (!resolution.Ok) return ToolAnswer.From(resolution);
        if (resolution.Devices.Count > 1)
            return ToolAnswer.From(ResolveResult.Fail(
                "Объясняю по одному устройству — уточните какое.",
                resolution.Devices.Take(Resolver.MaxCandidates)
                    .Select(d => $"{HouseSnapshot.DisplayName(d)} — {house.ZonePath(d.ZoneId)} (id {d.Id})").ToList()));

        var device = resolution.Devices[0];
        var capability = call.Args.String("capability");
        var events = await _kit.Api.GetEventsAsync(
            device.Id, capability, "state_change", _kit.Clock.UtcNow - Lookback, 30, ct);

        var name = HouseSnapshot.DisplayName(device);
        var changes = events
            .Where(e => !Vocabulary.IsNoiseCapability(e.CapabilityId))
            .OrderByDescending(e => e.Timestamp)
            .Take(MaxChanges)
            .ToList();
        if (changes.Count == 0)
            return ToolAnswer.Ok($"«{name}»: за последние 7 дней изменений в журнале нет.");

        var writer = _kit.Writer();
        writer.Line($"«{name}» ({house.ZonePath(device.ZoneId)}), последние изменения:");
        var names = new Dictionary<(string, string), string?>();
        foreach (var e in changes)
        {
            var unit = device.Capability(e.CapabilityId)?.Unit;
            var from = e.OldValue is { } o ? Values.Format(e.CapabilityId, o, unit) : "—";
            var to = e.NewValue is { } n ? Values.Format(e.CapabilityId, n, unit) : "—";
            var when = await _kit.Clock.FormatAsync(e.Timestamp, ct);
            var cause = await CauseAsync(e, house, names, ct);
            writer.Line($"- {when}: {Vocabulary.CapabilityLabel(e.CapabilityId)} {from} → {to} — {cause}.");
        }

        return ToolAnswer.Ok(writer.ToString());
    }

    private async Task<string> CauseAsync(
        EventRowDto e, HouseSnapshot house, Dictionary<(string, string), string?> cache, CancellationToken ct)
    {
        var id = e.TriggerId;
        var cause = e.TriggerSource switch
        {
            "rule" => $"правило «{await NameAsync("rule", id, house, cache, ct) ?? id ?? "?"}»",
            "block" => $"блок «{await NameAsync("block", id, house, cache, ct) ?? id ?? "?"}»",
            "scene" => $"сцена «{await NameAsync("scene", id, house, cache, ct) ?? id ?? "?"}»",
            "user" => id is null ? "человек из интерфейса (не опознан)" : $"{await NameAsync("user", id, house, cache, ct) ?? "человек"} вручную",
            "assistant" => $"ассистент «{await NameAsync("assistant", id, house, cache, ct) ?? "?"}»",
            "presence" => "присутствие" + (id is null ? "" : $" («{await NameAsync("device", id, house, cache, ct) ?? id}»)"),
            "ml" => "обученная модель",
            "device" => "само устройство (на месте или по своей логике — команды Домового не было)",
            var other => other,
        };

        if (InitiatorOf(e.Initiator) is var (kind, initiatorId) && kind is not null)
        {
            var who = kind switch
            {
                "user" => await NameAsync("user", initiatorId, house, cache, ct) ?? "человек",
                "assistant" => $"ассистент «{await NameAsync("assistant", initiatorId, house, cache, ct) ?? "?"}»",
                _ => null,
            };
            if (who is not null) cause += $", запустил {who}";
        }

        return cause;
    }

    /// <summary>Actor-string → (kind, id): <c>user:{id}</c>, <c>assistant:{channel}:{actorId}</c>.</summary>
    private static (string? Kind, string? Id) InitiatorOf(string? initiator)
    {
        if (string.IsNullOrWhiteSpace(initiator)) return (null, null);
        var colon = initiator.IndexOf(':');
        return colon < 0 ? (initiator, null) : (initiator[..colon], initiator[(colon + 1)..]);
    }

    private async Task<string?> NameAsync(
        string kind, string? id, HouseSnapshot house, Dictionary<(string, string), string?> cache, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(id)) return null;
        if (cache.TryGetValue((kind, id), out var known)) return known;

        // An assistant actor is "{channel}:{actorId}" — the token is the last part.
        var lookupId = kind == "assistant" ? id[(id.LastIndexOf(':') + 1)..] : id;
        var name = kind switch
        {
            "scene" => house.Scenes.FirstOrDefault(s => s.Id == id)?.Name,
            "device" => house.Device(id) is { } d ? HouseSnapshot.DisplayName(d) : null,
            _ => await _kit.Api.GetNameAsync(kind, lookupId, ct),
        };
        cache[(kind, id)] = name;
        return name;
    }
}
