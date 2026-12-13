// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

namespace Domovoy.PluginSupervisor.Configuration;

/// <summary>
/// Plugin supervisor configuration (roadmap Epic 1C). Bound from the <c>Supervisor</c> config section.
/// </summary>
public class SupervisorOptions
{
    public const string SectionName = "Supervisor";

    /// <summary>Root folder scanned for plugins; each plugin lives in a subfolder with a <c>plugin.json</c>.</summary>
    public string PluginsRoot { get; set; } = "plugins";

    /// <summary>
    /// Where the image keeps the first-party plugins it ships (Epic 3K delivery). They are copied into
    /// <see cref="PluginsRoot"/> on startup — see <c>BuiltInPluginSeeder</c> for the uninstall-respecting
    /// rules. Absent outside the container, in which case nothing is seeded.
    /// </summary>
    public string BuiltInPluginsDirectory { get; set; } = Plugins.BuiltInPluginSeeder.DefaultSourceDirectory;

    /// <summary>Whether this host has a usable GPU (resource gating). Declared, not auto-detected.</summary>
    public bool GpuAvailable { get; set; } = false;

    /// <summary>Whether this host has internet access (gates cloud plugins).</summary>
    public bool InternetAvailable { get; set; } = true;

    /// <summary>Total memory advertised to plugins for gating, MB. 0 = derive from the runtime.</summary>
    public int MemoryMbOverride { get; set; } = 0;

    /// <summary>Seconds to wait before restarting a crashed plugin (capped exponential backoff base).</summary>
    public int RestartBackoffSeconds { get; set; } = 10;

    /// <summary>Give up auto-restarting after this many consecutive crashes.</summary>
    public int MaxRestarts { get; set; } = 5;

    /// <summary>
    /// How long a plugin asked to stop (SIGTERM) may take to finish and say its last words before it is killed.
    /// Kept well under Docker's 10 s stop timeout: on host shutdown all plugins are asked at once.
    /// </summary>
    public int StopGraceSeconds { get; set; } = 5;

    // Plugin output (plan «логи плагинов» Л1, Л-Р6). ops_logs is shared by the whole house, so one plugin's
    // output is capped; excess is dropped and the journal says how much.

    /// <summary>Records per second a plugin may write on average.</summary>
    public double LogRatePerSecond { get; set; } = 50;

    /// <summary>Records a plugin may write in one burst before the average applies.</summary>
    public int LogBurst { get; set; } = 500;

    /// <summary>Longer lines are cut; the rest of the line is skipped, not buffered.</summary>
    public int LogMaxLineLength { get; set; } = 16 * 1024;

    /// <summary>Records kept in memory per plugin for its card.</summary>
    public int LogBufferSize { get; set; } = 500;

    /// <summary>Silence after which the last record of a burst is considered complete (stack traces arrive line by line).</summary>
    public int LogFlushMilliseconds { get; set; } = 200;
}
