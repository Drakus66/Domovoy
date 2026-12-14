// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

namespace Domovoy.PluginSupervisor.Plugins.Output;

/// <summary>
/// Everything one plugin has said, from both of its streams: rate-limited, kept in the ring buffer for the
/// plugin card and handed to the house journal through <see cref="IPluginLogSink"/>. Lives as long as the
/// plugin is installed, across restarts, so the card still shows why the previous run died.
/// </summary>
public sealed class PluginOutput
{
    private readonly string _pluginId;
    private readonly IPluginLogSink _sink;
    private readonly PluginLogLimiter _limiter;
    private readonly object _lock = new();

    public PluginOutput(string pluginId, PluginLogBuffer buffer, PluginLogLimiter limiter, IPluginLogSink sink)
    {
        _pluginId = pluginId;
        Buffer = buffer;
        _limiter = limiter;
        _sink = sink;
    }

    public PluginLogBuffer Buffer { get; }

    /// <summary>A record the plugin wrote. Dropped (and counted) when the plugin exceeds its rate.</summary>
    public void Accept(PluginLogRecord record, DateTime now)
    {
        lock (_lock)
        {
            ReportDropped(now);
            if (!_limiter.TryAcquire(now)) return;
            Emit(record);
        }
    }

    /// <summary>
    /// A note from the supervisor about this plugin (started, exited, stopped). Shown on the card only: the
    /// supervisor logs the same events under its own name, so the journal already has them.
    /// </summary>
    public void Note(string level, string message, DateTime now) =>
        Buffer.Append(new PluginLogRecord(now, level, message, null, PluginLogStreams.Supervisor, null));

    /// <summary>Periodic: reports a drop that ended with the plugin falling silent.</summary>
    public void Tick(DateTime now)
    {
        lock (_lock) ReportDropped(now);
    }

    private void ReportDropped(DateTime now)
    {
        if (_limiter.TakeDropped(now) is not { } dropped) return;

        var seconds = Math.Max(1, (int)Math.Round((now - dropped.Since).TotalSeconds));
        Emit(new PluginLogRecord(now, PluginLogLevels.Warning,
            $"Плагин писал слишком часто: пропущено записей — {dropped.Count} за {seconds} с",
            null, PluginLogStreams.Supervisor, null));
    }

    private void Emit(PluginLogRecord record)
    {
        Buffer.Append(record);
        try
        {
            _sink.Write(_pluginId, record);
        }
        catch
        {
            // The journal is best effort; the card's buffer already has the record.
        }
    }
}
