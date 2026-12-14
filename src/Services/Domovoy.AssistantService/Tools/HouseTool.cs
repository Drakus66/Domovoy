// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

using System.Text.Json;

using Domovoy.Access;
using Domovoy.AssistantService.Resolution;

namespace Domovoy.AssistantService.Tools;

/// <summary>How a tool answers. A request for confirmation is a result of its own, not an error: the door
/// asks the person and repeats the call with the confirmation.</summary>
public enum AnswerKind
{
    Ok = 0,
    Problem = 1,
    NeedsConfirmation = 2,
}

/// <summary>Compact text for a model to read, plus what kind of answer it is.</summary>
public sealed record ToolAnswer(AnswerKind Kind, string Text)
{
    public static ToolAnswer Ok(string text) => new(AnswerKind.Ok, text);
    public static ToolAnswer Problem(string text) => new(AnswerKind.Problem, text);
    public static ToolAnswer Confirm(string text) => new(AnswerKind.NeedsConfirmation, text);

    /// <summary>A failed resolution, worded with its candidates.</summary>
    public static ToolAnswer From(ResolveResult resolution)
    {
        var text = resolution.Problem ?? "Ничего не нашёл.";
        if (resolution.Candidates is { Count: > 0 } candidates)
            text += "\n" + string.Join("\n", candidates.Select(c => "- " + c));
        return Problem(text);
    }
}

/// <summary>One call: who asks and with which arguments.</summary>
public sealed record ToolCall(Caller Caller, ToolArgs Args);

/// <summary>
/// One house tool. Described once and served by every door — MCP today, the in-process dispatcher
/// session later. A tool states who may see it; what a call may actually do is decided per target by
/// <see cref="AccessPolicy"/> inside the tool.
/// </summary>
public interface IHouseTool
{
    string Name { get; }

    /// <summary>Short human title.</summary>
    string Title { get; }

    /// <summary>What the tool does and when to use it — read by a model.</summary>
    string Description { get; }

    /// <summary>JSON Schema of the arguments.</summary>
    JsonElement InputSchema { get; }

    /// <summary>True for tools that only read the house.</summary>
    bool ReadsOnly { get; }

    /// <summary>Whether the tool is listed to this caller at all. A tool the caller can never use is
    /// not shown — a read-only token does not even learn that control tools exist.</summary>
    bool IsAvailableTo(Caller caller);

    Task<ToolAnswer> InvokeAsync(ToolCall call, CancellationToken ct);
}

/// <summary>Shared parts of the tools.</summary>
public abstract class HouseToolBase : IHouseTool
{
    public abstract string Name { get; }
    public abstract string Title { get; }
    public abstract string Description { get; }
    public JsonElement InputSchema => _schema ??= JsonDocument.Parse(SchemaJson).RootElement.Clone();
    public abstract bool ReadsOnly { get; }
    public abstract bool IsAvailableTo(Caller caller);
    public abstract Task<ToolAnswer> InvokeAsync(ToolCall call, CancellationToken ct);

    /// <summary>Argument schema as JSON text.</summary>
    protected abstract string SchemaJson { get; }

    private JsonElement? _schema;

    /// <summary>Schema fragment of a target: a device name/id or a selector.</summary>
    protected const string TargetSchema = """
        {
          "type": "object",
          "description": "Что имеется в виду: устройство (имя или id) либо выборка по зоне/типу/свойству. Зона включает вложенные зоны; \"здесь\" — место запроса, если оно известно.",
          "properties": {
            "device": { "type": "string", "description": "Имя или id устройства" },
            "zone": { "type": "string", "description": "Имя или id зоны, например \"кухня\"" },
            "type": { "type": "string", "description": "Тип устройства: свет, выключатель, термостат, датчик климата, датчик движения, датчик открытия, замок, ворота, охрана, клапан" },
            "capability": { "type": "string", "description": "Свойство: on_off, brightness, temperature, temperature_setpoint, humidity, …" }
          }
        }
        """;
}
