// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

using Domovoy.Access;

namespace Domovoy.AssistantService.Tools;

/// <summary>
/// The one catalog of house tools. Every door lists and calls tools through here, so the filtering by the
/// caller's rights and the audit line happen in one place whatever the transport.
/// </summary>
public sealed class ToolCatalog
{
    private readonly IReadOnlyList<IHouseTool> _tools;
    private readonly ILogger<ToolCatalog> _logger;

    public ToolCatalog(IEnumerable<IHouseTool> tools, ILogger<ToolCatalog> logger)
    {
        _tools = tools.ToList();
        _logger = logger;
    }

    public IReadOnlyList<IHouseTool> All => _tools;

    /// <summary>The tools this caller may see.</summary>
    public IReadOnlyList<IHouseTool> ListFor(Caller caller) => _tools.Where(t => t.IsAvailableTo(caller)).ToList();

    public async Task<ToolAnswer> InvokeAsync(string name, Caller caller, ToolArgs args, CancellationToken ct)
    {
        var tool = _tools.FirstOrDefault(t => string.Equals(t.Name, name, StringComparison.Ordinal));

        // An unknown tool and one hidden from this caller answer alike: the list is the caller's whole world.
        if (tool is null || !tool.IsAvailableTo(caller))
            return ToolAnswer.Problem($"Инструмента «{name}» нет.");

        ToolAnswer answer;
        try
        {
            answer = await tool.InvokeAsync(new ToolCall(caller, args), ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Tool {Tool} failed for {Channel}:{Actor}", name, caller.Channel, caller.ActorId);
            return ToolAnswer.Problem("Не получилось выполнить — внутренняя ошибка дома. Попробуйте ещё раз позже.");
        }

        // Actions are audited at information level; reads only at debug — they change nothing.
        var level = tool.ReadsOnly ? LogLevel.Debug : LogLevel.Information;
        _logger.Log(level, "Tool {Tool} by {Channel}:{Actor} ({ActorName}) → {Outcome}",
            name, caller.Channel, caller.ActorId, caller.ActorName, answer.Kind);
        return answer;
    }
}
