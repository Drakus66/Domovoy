// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

namespace Domovoy.Contracts.Logging;

/// <summary>
/// A batch of operational log records travelling over the bus to the house journal (plan «логи плагинов» Л2).
/// A service that must not — or cannot — write to the database itself hands its records to db-gateway this
/// way; the first one is the plugin supervisor, which carries the output of every plugin.
/// </summary>
/// <param name="Records">Oldest first. Bounded by the producer; the consumer caps it again.</param>
public sealed record OpsLogBatchV1(IReadOnlyList<OpsLogRecordV1> Records);

/// <summary>
/// One record, in the vocabulary of <c>ops_logs</c>: Serilog level names, the rendered message, the exception as
/// text, and string properties. <c>Properties["Service"]</c> names the source the Activity Center shows
/// (<c>plugin:&lt;id&gt;</c> for plugin output).
/// </summary>
/// <param name="Timestamp">When it was written (UTC).</param>
/// <param name="Level">Serilog level name — see <see cref="OpsLogLevels"/>.</param>
/// <param name="Message">Rendered text.</param>
/// <param name="Exception">Exception or stack trace as text, if any.</param>
/// <param name="Properties">Flat string properties: <c>Service</c>, <c>SourceContext</c>, …</param>
public sealed record OpsLogRecordV1(
    DateTime Timestamp,
    string Level,
    string Message,
    string? Exception,
    IReadOnlyDictionary<string, string>? Properties);

/// <summary>Serilog level names — the only levels <c>ops_logs</c> holds.</summary>
public static class OpsLogLevels
{
    public const string Verbose = "Verbose";
    public const string Debug = "Debug";
    public const string Information = "Information";
    public const string Warning = "Warning";
    public const string Error = "Error";
    public const string Fatal = "Fatal";

    public static readonly IReadOnlyList<string> All = new[] { Verbose, Debug, Information, Warning, Error, Fatal };
}
