// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

using System.Text.Json;

using Domovoy.Updater.Configuration;
using Domovoy.Updater.Model;

using Microsoft.Extensions.Logging;

namespace Domovoy.Updater.Services;

/// <summary>
/// The run journal on the host (roadmap Epic 3K): <c>state/current-run.json</c> and <c>state/history.json</c>.
/// <para>
/// A class of its own because two processes write it: the updater, and the self-replace agent that finishes
/// the updater's own move after the updater is gone — and is the only one left to record whether that move
/// worked.
/// </para>
/// </summary>
public sealed class UpdateRunStore
{
    /// <summary>History kept on disk: nobody looks further back than this on a home system.</summary>
    public const int HistoryLimit = 20;

    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    private readonly UpdaterOptions _options;
    private readonly ILogger _logger;

    public UpdateRunStore(UpdaterOptions options, ILogger<UpdateRunStore> logger)
        : this(options, (ILogger)logger)
    {
    }

    public UpdateRunStore(UpdaterOptions options, ILogger logger)
    {
        _options = options;
        _logger = logger;
    }

    public UpdateRunState? GetCurrent()
    {
        try
        {
            if (!File.Exists(_options.CurrentRunFile)) return null;
            return JsonSerializer.Deserialize<UpdateRunState>(File.ReadAllText(_options.CurrentRunFile));
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Не удалось прочитать состояние прогона");
            return null;
        }
    }

    public IReadOnlyList<UpdateRunState> GetHistory()
    {
        try
        {
            if (!File.Exists(_options.HistoryFile)) return Array.Empty<UpdateRunState>();
            return JsonSerializer.Deserialize<List<UpdateRunState>>(File.ReadAllText(_options.HistoryFile))
                   ?? new List<UpdateRunState>();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Не удалось прочитать историю обновлений");
            return Array.Empty<UpdateRunState>();
        }
    }

    public void Persist(UpdateRunState run)
    {
        try
        {
            Directory.CreateDirectory(_options.StateDirectory);
            File.WriteAllText(_options.CurrentRunFile, JsonSerializer.Serialize(run, Json));
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Не удалось сохранить состояние прогона");
        }
    }

    /// <summary>Adds a finished run to the history, or replaces the entry with the same id.</summary>
    public void Archive(UpdateRunState run)
    {
        try
        {
            var history = GetHistory().ToList();
            var index = history.FindIndex(r => r.Id == run.Id);
            if (index >= 0) history[index] = run;
            else history.Add(run);

            if (history.Count > HistoryLimit) history = history.TakeLast(HistoryLimit).ToList();

            Directory.CreateDirectory(_options.StateDirectory);
            File.WriteAllText(_options.HistoryFile, JsonSerializer.Serialize(history, Json));
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Не удалось записать историю обновлений");
        }
    }

    /// <summary>
    /// Rewrites an already finished run wherever it is recorded — the current-run file if it is still the
    /// current one, and its history entry. False when the run is recorded nowhere.
    /// </summary>
    public bool Amend(string runId, Func<UpdateRunState, UpdateRunState> change)
    {
        var amended = false;

        if (GetCurrent() is { } current && current.Id == runId)
        {
            Persist(change(current));
            amended = true;
        }

        if (GetHistory().LastOrDefault(r => r.Id == runId) is { } archived)
        {
            Archive(change(archived));
            amended = true;
        }

        return amended;
    }

    /// <summary>Replaces (or adds) a step in a run's log; steps stay in time order.</summary>
    public static UpdateRunState WithStep(UpdateRunState run, string name, string status, string? detail = null)
    {
        var steps = run.Steps.Where(s => s.Name != name).ToList();
        steps.Add(new UpdateStep(name, status, DateTimeOffset.UtcNow, detail));
        return run with { Steps = steps.OrderBy(s => s.At).ToList() };
    }
}
