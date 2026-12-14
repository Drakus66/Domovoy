// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text.Json;

namespace Domovoy.PluginSupervisor.Plugins.Access;

/// <summary>
/// Each plugin as its own OS user (plan «учётки плагинов» Ф3, level B). The supervisor runs as root with a handful of
/// capabilities; a plugin gets a uid of its own (fixed per id, from <see cref="FirstUid"/>), its folder readable only
/// by it, a home of its own, no capabilities and <c>no_new_privs</c>. Then it cannot read the supervisor's
/// environment (<c>/proc/&lt;pid&gt;/environ</c>), the settings of other plugins, the supervisor's API socket, nor
/// signal another plugin. Off — with a warning — where that is impossible: Windows, or not running as root.
/// </summary>
public sealed class PluginIsolation
{
    public const int FirstUid = 20001;
    public const string UidFileName = ".plugin-uids.json";
    public const string Launcher = "setpriv";

    private readonly string _pluginsRoot;
    private readonly string _homesRoot;
    private readonly ILogger _logger;
    private readonly object _gate = new();
    private Dictionary<string, int> _uids = new(StringComparer.Ordinal);

    public PluginIsolation(string pluginsRoot, string homesRoot, bool wanted, ILogger logger)
    {
        _pluginsRoot = pluginsRoot;
        _homesRoot = homesRoot;
        _logger = logger;

        if (!wanted) Reason = "выключена настройкой Supervisor:IsolatePlugins";
        else if (!OperatingSystem.IsLinux()) Reason = "только в Linux";
        else if (geteuid() != 0) Reason = "супервизор запущен не от root (нужны топология 11 и права из compose)";
        Enabled = Reason is null;
    }

    /// <summary>Whether plugins run as their own users.</summary>
    [SupportedOSPlatformGuard("linux")]
    public bool Enabled { get; }

    /// <summary>Why isolation is off; null when on.</summary>
    public string? Reason { get; }

    /// <summary>
    /// Locks down what belongs to the supervisor: the plugins root lists for nobody (plugins only pass through it),
    /// its state files and the settings, upload and ESPHome-like service folders are root's alone.
    /// </summary>
    public void SecureRoot()
    {
        if (!Enabled) return;
        lock (_gate) LoadUids();

        TrySet(_pluginsRoot, 0, 0, Convert.ToInt32("711", 8));
        foreach (var path in Directory.EnumerateFileSystemEntries(_pluginsRoot))
        {
            var name = Path.GetFileName(path);
            if (!name.StartsWith('.')) continue; // a plugin folder — handled on its launch
            if (Directory.Exists(path)) SetTree(path, 0, 0, dirMode: "700", fileMode: "600");
            else TrySet(path, 0, 0, Convert.ToInt32("600", 8));
        }
        Directory.CreateDirectory(_homesRoot);
        TrySet(_homesRoot, 0, 0, Convert.ToInt32("711", 8));
    }

    /// <summary>
    /// Prepares <paramref name="pluginId"/>'s folder and home for its uid and returns the uid and home, or null when
    /// isolation is off.
    /// </summary>
    public (int Uid, string Home)? Prepare(string pluginId, string folder)
    {
        if (!Enabled) return null;
        var uid = UidFor(pluginId);

        // Its code: readable by its group only, nobody writes (an update replaces the folder).
        SetTree(folder, 0, uid, dirMode: "750", fileMode: "640", keepExecutable: true);

        var home = Path.Combine(_homesRoot, pluginId);
        Directory.CreateDirectory(home);
        TrySet(home, uid, uid, Convert.ToInt32("700", 8));
        return (uid, home);
    }

    /// <summary>
    /// The launcher's arguments that drop to <paramref name="uid"/> before running the plugin's command: no
    /// supplementary groups, no inheritable capabilities, no way to gain privileges back.
    /// </summary>
    public static IReadOnlyList<string> LauncherArgs(int uid, string command, IEnumerable<string> args) =>
    [
        $"--reuid={uid}", $"--regid={uid}", "--clear-groups", "--inh-caps=-all", "--no-new-privs", "--",
        command, .. args,
    ];

    /// <summary>The plugin's fixed uid, allocated on first launch and kept in <see cref="UidFileName"/>.</summary>
    public int UidFor(string pluginId)
    {
        lock (_gate)
        {
            if (_uids.Count == 0) LoadUids();
            if (_uids.TryGetValue(pluginId, out var uid)) return uid;
            uid = _uids.Count == 0 ? FirstUid : _uids.Values.Max() + 1;
            _uids[pluginId] = uid;
            SaveUids();
            return uid;
        }
    }

    private string UidFile => Path.Combine(_pluginsRoot, UidFileName);

    private void LoadUids()
    {
        try
        {
            if (File.Exists(UidFile))
                _uids = JsonSerializer.Deserialize<Dictionary<string, int>>(File.ReadAllText(UidFile))
                        ?? new Dictionary<string, int>(StringComparer.Ordinal);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Не прочитан {File} — uid плагинов будут выданы заново", UidFile);
        }
    }

    private void SaveUids()
    {
        if (!Enabled) return;
        var tmp = UidFile + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(_uids));
        TrySet(tmp, 0, 0, Convert.ToInt32("600", 8));
        File.Move(tmp, UidFile, overwrite: true);
    }

    [SupportedOSPlatform("linux")]
    private void SetTree(string root, int uid, int gid, string dirMode, string fileMode, bool keepExecutable = false)
    {
        var dir = Convert.ToInt32(dirMode, 8);
        var file = Convert.ToInt32(fileMode, 8);
        TrySet(root, uid, gid, dir);
        foreach (var path in Directory.EnumerateFileSystemEntries(root, "*", SearchOption.AllDirectories))
        {
            if (Directory.Exists(path)) { TrySet(path, uid, gid, dir); continue; }
            var mode = file;
            // An executable stays executable for its owner group (a native plugin), never for others.
            if (keepExecutable && (File.GetUnixFileMode(path) & (UnixFileMode.UserExecute | UnixFileMode.GroupExecute)) != 0)
                mode |= Convert.ToInt32("110", 8);
            TrySet(path, uid, gid, mode);
        }
    }

    /// <summary>
    /// Owner and mode; a filesystem that refuses (a Windows folder mounted in Docker Desktop) costs a warning, not the
    /// plugin — it then runs as its own user all the same, only its files are not private.
    /// </summary>
    [SupportedOSPlatform("linux")]
    private void TrySet(string path, int uid, int gid, int mode)
    {
        try
        {
            // Root here has no CAP_FOWNER, so it may change the mode only of what it owns: take the entry first
            // (a file the earlier non-root supervisor wrote, a home handed to a plugin), then give it away.
            Chown(path, 0, gid);
            File.SetUnixFileMode(path, (UnixFileMode)mode);
            if (uid != 0) Chown(path, uid, gid);
        }
        catch (Exception ex)
        {
            if (!_warned)
            {
                _warned = true;
                _logger.LogWarning("Права файлов плагинов не выставлены ({Path}: {Error}) — файловая система не даёт; " +
                                   "плагины работают под своими пользователями, но их файлы не закрыты друг от друга",
                    path, ex.Message);
            }
        }
    }

    private bool _warned;

    [SupportedOSPlatform("linux")]
    private static void Chown(string path, int uid, int gid)
    {
        if (lchown(path, uid, gid) != 0)
            throw new IOException($"chown: errno {Marshal.GetLastPInvokeError()}");
    }

    [DllImport("libc", SetLastError = true)]
    private static extern uint geteuid();

    [DllImport("libc", SetLastError = true)]
    private static extern int lchown(string path, int owner, int group);
}
