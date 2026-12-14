// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

namespace Domovoy.PluginSupervisor.Plugins.Output;

/// <summary>
/// One log record of a plugin, assembled from its stdout/stderr by the supervisor (plan «логи плагинов» Л1).
/// Levels use Serilog's names (<see cref="PluginLogLevels"/>) because that is what <c>ops_logs</c> and the
/// Activity Center already speak.
/// </summary>
public sealed record PluginLogRecord(
    DateTime Timestamp,
    string Level,
    string Message,
    string? Exception,
    string Stream,
    string? Category)
{
    /// <summary>Position in the plugin's ring buffer — assigned on append, used by the UI to fetch only news.</summary>
    public long Seq { get; init; }
}

/// <summary>Where a record came from.</summary>
public static class PluginLogStreams
{
    public const string Stdout = "stdout";
    public const string Stderr = "stderr";

    /// <summary>Written by the supervisor about the plugin (started, exited, lines dropped).</summary>
    public const string Supervisor = "supervisor";
}

/// <summary>Serilog level names — the vocabulary of <c>ops_logs</c>.</summary>
public static class PluginLogLevels
{
    public const string Verbose = "Verbose";
    public const string Debug = "Debug";
    public const string Information = "Information";
    public const string Warning = "Warning";
    public const string Error = "Error";
    public const string Fatal = "Fatal";

    /// <summary>
    /// Maps the level spellings plugins actually emit (Serilog, Microsoft.Extensions.Logging, the short
    /// console prefixes, Python's logging) onto Serilog names; null when the text is not a level at all.
    /// </summary>
    public static string? Normalize(string? level) => level?.Trim().ToLowerInvariant() switch
    {
        "verbose" or "trace" or "trce" or "vrb" => Verbose,
        "debug" or "dbug" or "dbg" => Debug,
        "information" or "info" or "inf" => Information,
        "warning" or "warn" or "wrn" => Warning,
        "error" or "fail" or "err" => Error,
        "fatal" or "critical" or "crit" or "ftl" => Fatal,
        _ => null,
    };
}
