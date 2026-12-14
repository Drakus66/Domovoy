// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

using Domovoy.PluginSupervisor.Configuration;
using Domovoy.PluginSupervisor.Plugins.Access;
using Domovoy.PluginSupervisor.Plugins.Output;
using Domovoy.PluginSupervisor.Resources;

using Microsoft.Extensions.Options;

namespace Domovoy.PluginSupervisor.Plugins;

/// <summary>
/// Registry + supervisor for integration plugins (roadmap Epic 1C). On startup it discovers manifests,
/// gates each on host resources (resource-aware modularity), and auto-starts the satisfiable ones as
/// <b>separate OS processes</b> — so a plugin crash is isolated and never takes down the core. A periodic
/// monitor detects exits and restarts crashed plugins with capped backoff. Operators can start/stop
/// plugins via the API. (In-process ALC plugins and container-per-plugin orchestration are later steps.)
/// </summary>
public sealed class PluginSupervisor : BackgroundService
{
    private readonly SupervisorOptions _options;
    private readonly ILogger<PluginSupervisor> _logger;
    private readonly ConcurrentDictionary<string, PluginEntry> _plugins = new();
    private readonly ConcurrentDictionary<string, PluginOutput> _outputs = new();
    private readonly IPluginLogSink _logSink;
    private readonly PluginCredentials _credentials;
    private readonly object _installLock = new();
    private HostResources _host = new(0, 0, false, false);
    private FileSystemWatcher? _watcher;

    public PluginSupervisor(
        IOptions<SupervisorOptions> options, ILogger<PluginSupervisor> logger, IPluginLogSink logSink,
        PluginCredentials credentials, PluginIngressRelay relay)
    {
        _options = options.Value;
        _logger = logger;
        _logSink = logSink;
        _credentials = credentials;
        // A plugin's refused device message is news for its card, not only for the house journal.
        relay.Refused = (id, reason) => OutputFor(id).Note(PluginLogLevels.Warning, reason, DateTime.UtcNow);
    }

    public PluginCredentials Credentials => _credentials;

    public HostResources Host => _host;
    public IReadOnlyCollection<PluginEntry> Plugins => _plugins.Values.ToList();
    public PluginEntry? Get(string id) => _plugins.TryGetValue(id, out var e) ? e : null;

    /// <summary>The plugin's recent output for its card, or null when it never ran since the supervisor started.</summary>
    public PluginLogBuffer? GetLogs(string id) => _outputs.TryGetValue(id, out var o) ? o.Buffer : null;

    private PluginOutput OutputFor(string id) => _outputs.GetOrAdd(id, key => new PluginOutput(
        key,
        new PluginLogBuffer(_options.LogBufferSize),
        new PluginLogLimiter(_options.LogRatePerSecond, _options.LogBurst),
        _logSink));

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Off the host's start path: issuing credentials calls the broker, which may be slow to answer.
        await Task.Yield();

        _host = HostResources.Detect(_options);
        _logger.LogInformation("Host resources: {Cores} cores, {Mem} MB, GPU={Gpu}, Internet={Net}",
            _host.CpuCores, _host.MemoryMb, _host.Gpu, _host.Internet);

        // Before discovery, and before anything is launched: the first-party plugins this image carries are
        // laid out on the host volume, so the update channel delivers them like any other component.
        BuiltInPluginSeeder.Seed(_options.BuiltInPluginsDirectory, _options.PluginsRoot, _logger);
        // Leftover plugin users of a supervisor that died go; the supervisor's own files are locked down (Ф1, Ф3).
        _credentials.Startup();

        foreach (var entry in ManifestLoader.Discover(_options.PluginsRoot, _logger))
        {
            Classify(entry);
            _plugins[entry.Manifest.Id] = entry;
            if (entry.Status == PluginStatus.Discovered && entry.Manifest.AutoStart)
                Launch(entry);
        }

        StartWatching();

        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(5));
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                try { Monitor(); ReconcileNewFolders(); }
                catch (Exception ex) { _logger.LogError(ex, "Plugin monitor tick failed"); }
                if (!await timer.WaitForNextTickAsync(stoppingToken)) break;
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // The host is stopping: fall through and stop the plugins ourselves.
        }

        _watcher?.Dispose();
        var entries = _plugins.Values.ToList();
        _logger.LogInformation("Stopping {Count} running plugin(s)",
            entries.Count(e => e.Process is { HasExited: false }));
        // All at once: the plugins finish side by side, so stuck ones cost one grace period in total, not one
        // each — the journal's last flush still has to fit into Docker's stop timeout after this.
        if (entries.Count > 0)
            Parallel.ForEach(entries, new ParallelOptions { MaxDegreeOfParallelism = entries.Count }, KillProcess);
    }

    /// <summary>Decide the initial status from the operator switch + resource gating.</summary>
    private void Classify(PluginEntry entry)
    {
        if (!entry.Manifest.Enabled)
        {
            entry.Status = PluginStatus.Disabled;
            return;
        }

        var (ok, reason) = _host.CanSatisfy(entry.Manifest.Resources);
        if (!ok)
        {
            entry.Status = PluginStatus.Blocked;
            entry.Detail = reason;
            _logger.LogInformation("Plugin {Id} blocked: {Reason}", entry.Manifest.Id, reason);
            return;
        }

        entry.Status = PluginStatus.Discovered;
        entry.Detail = null;
    }

    /// <summary>Operator start. Honours resource gating; clears the operator-stop flag.</summary>
    public string Start(string id)
    {
        var entry = Get(id);
        if (entry is null) return "not found";
        if (entry.Status == PluginStatus.Disabled) return "plugin is disabled in its manifest";

        var (ok, reason) = _host.CanSatisfy(entry.Manifest.Resources);
        if (!ok) { entry.Status = PluginStatus.Blocked; entry.Detail = reason; return reason ?? "blocked"; }

        // Under the entry's lock: a restart the monitor has due must not launch a second process beside this one.
        lock (entry.Lifecycle)
        {
            if (entry.IsAlive) return "already running";

            entry.StoppedByOperator = false;
            entry.RestartCount = 0;
            Launch(entry);
            return entry.Status == PluginStatus.Running ? "started" : (entry.Detail ?? "failed to start");
        }
    }

    /// <summary>Operator stop. Suppresses auto-restart until started again.</summary>
    public string Stop(string id)
    {
        var entry = Get(id);
        if (entry is null) return "not found";
        entry.StoppedByOperator = true;
        entry.NextRestartAt = null;
        KillProcess(entry);
        entry.Status = PluginStatus.Stopped;
        OutputFor(id).Note(PluginLogLevels.Information, "Остановлен владельцем", DateTime.UtcNow);
        return "stopped";
    }

    /// <summary>
    /// Installs a plugin from an uploaded <c>.zip</c> package (roadmap Epic 1C — UI install): stage + validate
    /// the archive, move it into the plugins root under its manifest id (replacing any previous version), then
    /// register it and auto-start it — no container access, no restart. This is the explicit "new plugin
    /// loaded" event; the file-watcher and periodic reconcile below cover packages dropped in out-of-band.
    /// </summary>
    public async Task<InstallResult> InstallAsync(Stream zip, CancellationToken ct)
    {
        var stagingRoot = Path.Combine(_options.PluginsRoot, ManifestLoader.StagingFolderName);
        Directory.CreateDirectory(stagingRoot);
        var stageId = Guid.NewGuid().ToString("N");
        var stageDir = Path.Combine(stagingRoot, stageId);

        // Copy the upload to disk first so the (synchronous) zip extraction doesn't block on the network stream.
        var tempZip = Path.Combine(stagingRoot, stageId + ".zip");
        try
        {
            await using (var fs = File.Create(tempZip)) await zip.CopyToAsync(fs, ct);

            PluginPackage.Staged staged;
            try
            {
                await using var read = File.OpenRead(tempZip);
                staged = PluginPackage.Stage(read, stagingRoot, stageId);
            }
            catch (InvalidPluginPackageException ex)
            {
                return new InstallResult(InstallOutcome.BadRequest, ex.Message, null);
            }

            lock (_installLock)
            {
                var id = staged.Manifest.Id;
                var target = Path.Combine(_options.PluginsRoot, id);

                if (_plugins.TryGetValue(id, out var existing))
                {
                    existing.StoppedByOperator = false;
                    KillProcess(existing); // release file handles before overwriting the folder
                }

                try
                {
                    if (Directory.Exists(target)) Directory.Delete(target, recursive: true);
                    Directory.Move(staged.Folder, target);
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Failed to place plugin {Id}", id);
                    return new InstallResult(InstallOutcome.Error, $"could not place plugin: {ex.Message}", null);
                }

                var entry = RegisterFolder(target, force: true);
                _logger.LogInformation("Installed plugin {Id} from upload → {Status}", id, entry?.Status);
                return entry is null
                    ? new InstallResult(InstallOutcome.Error, "installed but manifest could not be re-read", null)
                    : new InstallResult(InstallOutcome.Installed, "installed", entry);
            }
        }
        finally
        {
            PluginPackage.TryDelete(stageDir);
            try { if (File.Exists(tempZip)) File.Delete(tempZip); } catch { /* best effort */ }
        }
    }

    /// <summary>Stop a plugin and delete its folder from the plugins root (UI uninstall).</summary>
    public string Uninstall(string id)
    {
        lock (_installLock)
        {
            var entry = Get(id);
            if (entry is null) return "not found";

            entry.StoppedByOperator = true;
            KillProcess(entry);
            _credentials.Forget(id);
            _plugins.TryRemove(id, out _);
            _outputs.TryRemove(id, out _);

            try
            {
                if (Directory.Exists(entry.Folder)) Directory.Delete(entry.Folder, recursive: true);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Removed plugin {Id} from the registry but could not delete its folder", id);
                return "unregistered; folder could not be deleted";
            }

            _logger.LogInformation("Uninstalled plugin {Id}", id);
            return "uninstalled";
        }
    }

    /// <summary>
    /// (Re)register the plugin in <paramref name="folder"/> from its manifest and start it if satisfiable.
    /// With <paramref name="force"/> a running plugin is replaced (used by install); without it, an already
    /// running plugin is left untouched (used by the watcher/reconcile so they never thrash a live plugin).
    /// </summary>
    private PluginEntry? RegisterFolder(string folder, bool force)
    {
        if (!ManifestLoader.TryLoad(folder, _logger, out var entry)) return null;
        var id = entry.Manifest.Id;

        if (_plugins.TryGetValue(id, out var existing))
        {
            if (existing.IsAlive && !force) return existing;
            KillProcess(existing);
        }

        Classify(entry);
        _plugins[id] = entry;
        if (entry.Status == PluginStatus.Discovered && entry.Manifest.AutoStart)
            Launch(entry);
        return entry;
    }

    private void StartWatching()
    {
        try
        {
            Directory.CreateDirectory(_options.PluginsRoot);
            _watcher = new FileSystemWatcher(_options.PluginsRoot, "plugin.json")
            {
                IncludeSubdirectories = true,
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.Size,
            };
            _watcher.Created += OnManifestChanged;
            _watcher.Changed += OnManifestChanged;
            _watcher.EnableRaisingEvents = true;
            _logger.LogInformation("Watching {Root} for new/updated plugins", _options.PluginsRoot);
        }
        catch (Exception ex)
        {
            // Some mounted filesystems don't support inotify — the 5s reconcile still picks new plugins up.
            _logger.LogWarning(ex, "Plugin file-watcher unavailable; falling back to periodic reconcile only");
        }
    }

    private void OnManifestChanged(object sender, FileSystemEventArgs e)
    {
        var folder = Path.GetDirectoryName(e.FullPath);
        if (folder is null || folder.Contains(ManifestLoader.StagingFolderName, StringComparison.Ordinal)) return;

        try
        {
            lock (_installLock)
            {
                var entry = RegisterFolder(folder, force: false);
                if (entry is not null)
                    _logger.LogInformation("Picked up plugin {Id} via watcher → {Status}", entry.Manifest.Id, entry.Status);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to handle plugin change at {Folder}", folder);
        }
    }

    /// <summary>Safety net for filesystems where inotify is unreliable: register any new plugin folder.</summary>
    private void ReconcileNewFolders()
    {
        if (!Directory.Exists(_options.PluginsRoot)) return;

        foreach (var folder in Directory.EnumerateDirectories(_options.PluginsRoot))
        {
            if (string.Equals(Path.GetFileName(folder), ManifestLoader.StagingFolderName, StringComparison.Ordinal))
                continue;
            if (!File.Exists(Path.Combine(folder, "plugin.json"))) continue;
            if (_plugins.Values.Any(p => string.Equals(p.Folder, folder, StringComparison.Ordinal))) continue;

            lock (_installLock)
            {
                var entry = RegisterFolder(folder, force: false);
                if (entry is not null)
                    _logger.LogInformation("Reconciled new plugin {Id} → {Status}", entry.Manifest.Id, entry.Status);
            }
        }
    }

    private void Launch(PluginEntry entry)
    {
        var m = entry.Manifest;
        if (!string.Equals(m.Kind, "process", StringComparison.OrdinalIgnoreCase))
        {
            entry.Status = PluginStatus.Failed;
            entry.Detail = $"unsupported plugin kind '{m.Kind}' (only 'process')";
            return;
        }
        if (string.IsNullOrWhiteSpace(m.Command))
        {
            entry.Status = PluginStatus.Failed;
            entry.Detail = "manifest has no command";
            return;
        }

        PluginLaunchPlan plan;
        try
        {
            plan = _credentials.Prepare(m, entry.Folder, DeviceSourcesOfOthers(m.Id));
            entry.Grant = plan.Grant;
            entry.Uid = plan.Uid;
        }
        catch (PluginAccessException ex)
        {
            // The manifest asks for what cannot be granted: no amount of waiting fixes that.
            entry.Status = PluginStatus.Failed;
            entry.Detail = $"права: {ex.Message}";
            _logger.LogError("Plugin {Id} not started: {Detail}", m.Id, entry.Detail);
            OutputFor(m.Id).Note(PluginLogLevels.Error, $"Не запущен — права из манифеста не выдать: {ex.Message}", DateTime.UtcNow);
            return;
        }
        catch (PluginCredentialsUnavailableException ex)
        {
            // Fail closed and wait: a plugin is never started without credentials of its own.
            var retry = TimeSpan.FromSeconds(_options.RestartBackoffSeconds);
            entry.Status = PluginStatus.Starting;
            entry.Process = null;
            entry.NextRestartAt = DateTime.UtcNow + retry;
            entry.Detail = $"{ex.Message}; повтор через {retry.TotalSeconds:0} с";
            _logger.LogWarning("Plugin {Id} waits: {Detail}", m.Id, entry.Detail);
            OutputFor(m.Id).Note(PluginLogLevels.Warning, $"Ждёт: {entry.Detail}", DateTime.UtcNow);
            return;
        }

        try
        {
            entry.Status = PluginStatus.Starting;
            // Output is captured, not inherited (plan «логи плагинов» Л1): each line is attributed to this
            // plugin by the pipe it came through, so a plugin cannot speak in another's name.
            var psi = new ProcessStartInfo
            {
                FileName = plan.FileName,
                WorkingDirectory = entry.Folder,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8,
            };
            foreach (var arg in plan.Arguments) psi.ArgumentList.Add(arg);
            // Its own environment only (plan «учётки плагинов» Р7): nothing of the supervisor's secrets.
            psi.Environment.Clear();
            foreach (var (name, value) in plan.Environment) psi.Environment[name] = value;

            var output = OutputFor(m.Id);
            var process = Process.Start(psi)
                ?? throw new InvalidOperationException("Process.Start returned null");

            var flushAfter = TimeSpan.FromMilliseconds(_options.LogFlushMilliseconds);
            entry.OutputPumps = Task.WhenAll(
                PluginOutputPump.RunAsync(process.StandardOutput, PluginLogStreams.Stdout, output,
                    _options.LogMaxLineLength, flushAfter),
                PluginOutputPump.RunAsync(process.StandardError, PluginLogStreams.Stderr, output,
                    _options.LogMaxLineLength, flushAfter));

            entry.Process = process;
            entry.Status = PluginStatus.Running;
            entry.Detail = null;
            entry.NextRestartAt = null;
            entry.LastStartedAt = DateTime.UtcNow;
            _logger.LogInformation("Started plugin {Id} (pid {Pid}, uid {Uid})", m.Id, process.Id, plan.Uid?.ToString() ?? "—");
            output.Note(PluginLogLevels.Information, $"Запущен (pid {process.Id})", DateTime.UtcNow);
        }
        catch (Exception ex)
        {
            ReleaseCredentials(entry);
            entry.Status = PluginStatus.Failed;
            entry.Detail = ex.Message;
            _logger.LogError(ex, "Failed to start plugin {Id}", m.Id);
            OutputFor(m.Id).Note(PluginLogLevels.Error, $"Не удалось запустить: {ex.Message}", DateTime.UtcNow);
        }
    }

    /// <summary>Device sources other registered plugins speak for (source → plugin id), for the uniqueness check.</summary>
    private Dictionary<string, string> DeviceSourcesOfOthers(string id)
    {
        var taken = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var other in _plugins.Values.Where(e => e.Manifest.Id != id && e.Status != PluginStatus.Disabled))
        {
            IReadOnlyList<string> sources;
            try { sources = PluginAccessCompiler.DeviceSources(other.Manifest); }
            catch (PluginAccessException) { continue; }
            foreach (var source in sources) taken.TryAdd(source, other.Manifest.Id);
        }
        return taken;
    }

    /// <summary>The plugin's bus user and token go with its process (plan «учётки плагинов» Ф1, Ф2).</summary>
    private void ReleaseCredentials(PluginEntry entry)
    {
        if (entry.Grant is null) return;
        entry.Grant = null;
        _credentials.Release(entry.Manifest.Id);
    }

    /// <summary>Detect exits, isolate failures, and restart crashed plugins with capped backoff.</summary>
    private void Monitor()
    {
        var now = DateTime.UtcNow;
        foreach (var output in _outputs.Values) output.Tick(now);

        foreach (var entry in _plugins.Values)
        {
            // A start or stop in progress (operator, install, shutdown) owns the entry: an exit it causes is not a
            // crash, and the next tick looks again.
            if (!System.Threading.Monitor.TryEnter(entry.Lifecycle)) continue;
            try { Supervise(entry, now); }
            finally { System.Threading.Monitor.Exit(entry.Lifecycle); }
        }
    }

    private void Supervise(PluginEntry entry, DateTime now)
    {
        // Pending restart due?
        if (entry.Status == PluginStatus.Starting && entry.Process is null
            && entry.NextRestartAt is { } due && now >= due)
        {
            Launch(entry);
            return;
        }

        if (entry.Process is null) return;
        if (!entry.Process.HasExited) return;

        // The process exited. Its last lines — usually the reason — may still be in the pipe: let the
        // pumps drain them before the handle (and with it the streams) is disposed.
        var exitCode = SafeExitCode(entry.Process);
        DrainOutput(entry);
        entry.Process.Dispose();
        entry.Process = null;
        entry.LastExitAt = now;
        ReleaseCredentials(entry);

        if (entry.StoppedByOperator)
        {
            entry.Status = PluginStatus.Stopped;
            return;
        }

        entry.RestartCount = RestartsBeforeExit(
            entry.RestartCount, entry.LastStartedAt, now, TimeSpan.FromSeconds(_options.RestartStableSeconds));

        if (entry.Manifest.AutoStart && entry.RestartCount < _options.MaxRestarts)
        {
            entry.RestartCount++;
            var backoff = TimeSpan.FromSeconds(_options.RestartBackoffSeconds * entry.RestartCount);
            entry.NextRestartAt = now + backoff;
            entry.Status = PluginStatus.Starting;
            entry.Detail = $"exited (code {exitCode}); restart {entry.RestartCount}/{_options.MaxRestarts} in {backoff.TotalSeconds:0}s";
            _logger.LogWarning("Plugin {Id} {Detail}", entry.Manifest.Id, entry.Detail);
            OutputFor(entry.Manifest.Id).Note(PluginLogLevels.Warning,
                $"Завершился с кодом {exitCode}; перезапуск {entry.RestartCount} из {_options.MaxRestarts} через {backoff.TotalSeconds:0} с",
                now);
        }
        else
        {
            entry.Status = PluginStatus.Failed;
            entry.Detail = $"exited (code {exitCode}); giving up after {entry.RestartCount} restart(s)";
            _logger.LogError("Plugin {Id} {Detail}", entry.Manifest.Id, entry.Detail);
            OutputFor(entry.Manifest.Id).Note(PluginLogLevels.Error,
                $"Завершился с кодом {exitCode}; перезапусков больше не будет (было {entry.RestartCount})", now);
        }
    }

    /// <summary>
    /// The crash count to judge an exit by. "Consecutive crashes" is what <see cref="SupervisorOptions.MaxRestarts"/>
    /// caps: a process that stayed up for <paramref name="stableWindow"/> before exiting broke the streak, so the
    /// count starts over — otherwise rare crashes would add up over weeks into a permanent <c>Failed</c>.
    /// </summary>
    public static int RestartsBeforeExit(int restartCount, DateTime? lastStartedAt, DateTime exitedAt, TimeSpan stableWindow) =>
        lastStartedAt is { } started && exitedAt - started >= stableWindow ? 0 : restartCount;

    /// <summary>
    /// Stops the plugin's process: asks first (SIGTERM — a .NET host then stops its services and logs it), kills
    /// the process tree when that is not possible or the plugin overstays <see cref="SupervisorOptions.StopGraceSeconds"/>.
    /// A deliberate stop also cancels a pending crash restart, so the old entry is not relaunched while its folder is
    /// replaced. Runs under the entry's <see cref="PluginEntry.Lifecycle"/>, out of the monitor's way.
    /// </summary>
    private void KillProcess(PluginEntry entry)
    {
        lock (entry.Lifecycle)
        {
            entry.NextRestartAt = null;
            try
            {
                if (entry.Process is { HasExited: false } p
                    && !(RequestStop(p) && p.WaitForExit(TimeSpan.FromSeconds(_options.StopGraceSeconds))))
                {
                    p.Kill(entireProcessTree: true);
                    p.WaitForExit(KillWait);
                }
                DrainOutput(entry);
                entry.Process?.Dispose();
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Error stopping plugin {Id}", entry.Manifest.Id);
            }
            finally
            {
                entry.Process = null;
                // Only once the process is gone: deleting the user first would show up as a dropped connection.
                ReleaseCredentials(entry);
            }
        }
    }

    // A killed process is gone at once, and its pipes close with it: these bound a stop that went wrong, and keep
    // grace + kill + drain within Docker's stop timeout together with the journal's last flush.
    private static readonly TimeSpan KillWait = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan DrainWait = TimeSpan.FromSeconds(1);

    /// <summary>SIGTERM to the process; false where there is no such signal (Windows) or it could not be sent.</summary>
    private static bool RequestStop(Process process)
    {
        if (OperatingSystem.IsWindows()) return false;
        try
        {
            return SendSignal(process.Id, SigTerm) == 0;
        }
        catch (Exception)
        {
            return false;
        }
    }

    private const int SigTerm = 15;

    [DllImport("libc", EntryPoint = "kill", SetLastError = true)]
    private static extern int SendSignal(int pid, int signal);

    /// <summary>Gives the output pumps a moment to read what the exited process left in its pipes.</summary>
    private static void DrainOutput(PluginEntry entry)
    {
        if (entry.OutputPumps is not { } pumps) return;
        try { pumps.Wait(DrainWait); }
        catch { /* a pump failing to drain must not stop supervision */ }
        entry.OutputPumps = null;
    }

    private static int SafeExitCode(Process p)
    {
        try { return p.ExitCode; } catch { return -1; }
    }
}
