// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

using System.Formats.Tar;
using System.IO.Compression;
using System.Text.Json;

using Docker.DotNet;
using Docker.DotNet.Models;

using Domovoy.Updater.Configuration;
using Domovoy.Updater.Model;

using Microsoft.Extensions.Logging;

namespace Domovoy.Updater.Services;

/// <summary>
/// Which topology version is applied, and where it came from.
/// <para>
/// Two versions, on purpose: <paramref name="Version"/> is the compatibility version components declare
/// against (<c>requires: topology >= 2</c>), while <paramref name="Release"/> is the full build tag the
/// bundle shipped under. Without the second one the resolver compares the installed bundle as
/// <c>"3.0"</c> against <c>"3.0.57-dev"</c> in the channel and offers the very same topology forever.
/// Null on state written before this field existed.
/// </para>
/// <para>
/// <paramref name="Directory"/> is the release directory the bundle was laid out in. Bundles are staged per
/// full release (<c>topology-11.0.57</c>), so the compatibility version alone no longer names a directory.
/// Null on state written before this field existed.
/// </para>
/// </summary>
public sealed record TopologyState(
    int Version, string Digest, DateTimeOffset AppliedAt, string? Release = null, string? Directory = null);

/// <summary>
/// Where <c>current</c> pointed and which topology was recorded as applied, taken before a run touches either —
/// what that run's rollback (or its automatic restore after a failure) returns to.
/// </summary>
public sealed record TopologySnapshot(string? Directory, TopologyState? State);

/// <summary>
/// Owns the deployment topology on the host (roadmap Epic 3K).
///
/// <para><b>Why this exists.</b> Recreating a container from its own inspect config cannot introduce
/// a new environment variable, volume or service — so without this, every release that changes the
/// compose file would send the owner to the server over SSH. Instead the compose file ships <i>as
/// part of the release</i>: this class fetches the bundle, lays it out under <c>releases/</c>, tops
/// up <c>.env</c> from the template, runs the declared migrations and flips the <c>current</c>
/// symlink. Rolling back is flipping it the other way.</para>
///
/// <para>The split of ownership is deliberate and mirrors <c>/usr</c> versus <c>/etc</c>: the shipped
/// compose is ours and read-only, while <c>.env</c> and <c>docker-compose.override.yml</c> belong to
/// the owner and are never rewritten.</para>
/// </summary>
public sealed class TopologyManager
{
    private readonly UpdaterOptions _options;
    private readonly RegistryClient _registry;
    private readonly IDockerClient _docker;
    private readonly ILogger<TopologyManager> _logger;

    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    /// <summary>Prefix of every release directory under <c>releases/</c>.</summary>
    private const string ReleasePrefix = "topology-";

    /// <summary>Prefix of a bundle being downloaded — never pointed at, removed by the next prune.</summary>
    private const string StagingPrefix = ".staging-";

    /// <summary>Longest a declared migration step may run inside a service before the topology step fails.</summary>
    private static readonly TimeSpan HookTimeout = TimeSpan.FromMinutes(15);

    public TopologyManager(
        UpdaterOptions options, RegistryClient registry, IDockerClient docker, ILogger<TopologyManager> logger)
    {
        _options = options;
        _registry = registry;
        _docker = docker;
        _logger = logger;
    }

    /// <summary>Applied topology, or null on an installation that has never applied one.</summary>
    public TopologyState? GetApplied()
    {
        try
        {
            if (!File.Exists(_options.TopologyStateFile)) return null;
            return JsonSerializer.Deserialize<TopologyState>(File.ReadAllText(_options.TopologyStateFile));
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Не удалось прочитать состояние топологии");
            return null;
        }
    }

    /// <summary>
    /// Represents the topology as an installed component so the resolver can treat
    /// <c>requires: topology</c> like any other dependency, with no special-casing.
    /// </summary>
    public InstalledComponent? AsInstalledComponent()
    {
        var state = GetApplied();
        if (state is null) return null;

        // Полный тег, если он записан; иначе — версия совместимости, как писали раньше.
        var version = state.Release is { Length: > 0 } release ? release : $"{state.Version}.0";

        return new InstalledComponent(
            Name: ReleaseSource.TopologyComponent,
            Container: "",
            Repository: ReleaseSource.RepositoryOf(ReleaseSource.TopologyComponent),
            Tag: "",
            Digest: state.Digest,
            Version: version,
            Deps: new ComponentDeps
            {
                Component = ReleaseSource.TopologyComponent,
                Version = version,
                Provides = new Dictionary<string, ProvidedInterface>
                {
                    [WellKnownInterfaces.Topology] = new() { Version = state.Version, MinCompat = 1 },
                },
            });
    }

    /// <summary>
    /// Release directory for a bundle: one per full release (<c>topology-11.0.57</c>), never per compatibility
    /// version. Per-major directories meant a patch release re-staged into the very directory <c>current</c>
    /// pointed at — deleted first, so an interrupted download left compose pointing into nothing.
    /// </summary>
    public string ReleaseDirectoryFor(string release)
    {
        var safe = new string(release.Select(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_' ? c : '_').ToArray());
        if (safe.Length == 0 || safe.Trim('.').Length == 0) safe = "unknown";
        return Path.Combine(_options.ReleasesDirectory, ReleasePrefix + safe);
    }

    /// <summary>
    /// Downloads a bundle by digest and lays it out under <c>releases/topology-&lt;release&gt;/</c>.
    /// Nothing outside <c>releases/</c> is touched — applying is a separate, reversible step. The bundle is
    /// unpacked into a scratch directory first and moved into place only once complete, and the directory
    /// <c>current</c> points at is never deleted.
    /// </summary>
    public async Task<string> StageAsync(string digest, string release, CancellationToken ct)
    {
        var target = ReleaseDirectoryFor(release);
        var staging = Path.Combine(_options.ReleasesDirectory, StagingPrefix + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(staging);

        try
        {
            _logger.LogInformation("Скачивание бандла топологии {Release} ({Digest})", release, digest);

            await using (var layer = await _registry.DownloadSingleLayerAsync(
                             ReleaseSource.RepositoryOf(ReleaseSource.TopologyComponent), digest, ct))
            await using (var gzip = new GZipStream(layer, CompressionMode.Decompress))
            {
                await TarFile.ExtractToDirectoryAsync(gzip, staging, overwriteFiles: true, ct);
            }

            if (!File.Exists(Path.Combine(staging, "docker-compose.yml")))
                throw new InvalidOperationException("В бандле топологии нет docker-compose.yml.");

            if (SamePath(target, CurrentTarget()))
            {
                // Тот же релиз уже живой — его каталог не трогаем: на него смотрит compose.
                Directory.Delete(staging, recursive: true);
                return target;
            }

            if (Directory.Exists(target)) Directory.Delete(target, recursive: true);
            Directory.Move(staging, target);
            return target;
        }
        catch
        {
            TryDelete(staging);
            throw;
        }
    }

    /// <summary>
    /// Makes a staged bundle the live one: top up <c>.env</c>, copy shipped configs, run migrations,
    /// flip the <c>current</c> symlink. Returns the keys added to <c>.env</c> so the UI can show them.
    /// </summary>
    public async Task<IReadOnlyList<string>> ApplyAsync(
        string stagedDirectory, int version, string digest, string release, CancellationToken ct)
    {
        var addedKeys = await MergeEnvAsync(stagedDirectory, ct);
        CopyAssets(stagedDirectory);

        var manifestPath = Path.Combine(stagedDirectory, "manifest.json");
        if (File.Exists(manifestPath))
        {
            using var doc = JsonDocument.Parse(await File.ReadAllTextAsync(manifestPath, ct));
            if (doc.RootElement.TryGetProperty("hooks", out var hooks) && hooks.ValueKind == JsonValueKind.Array)
                await RunHooksAsync(hooks, ct);
        }

        SwitchCurrent(stagedDirectory);
        WriteState(new TopologyState(version, digest, DateTimeOffset.UtcNow, release, Path.GetFullPath(stagedDirectory)));

        _logger.LogInformation("Топология переключена на v{Version} ({Release})", version, release);
        return addedKeys;
    }

    /// <summary>What a run returns to: the live release directory and the recorded state, as they are now.</summary>
    public TopologySnapshot Snapshot() => new(CurrentTarget(), GetApplied());

    /// <summary>
    /// Returns <c>current</c>, the shipped configs and the recorded state to a snapshot. False when the
    /// snapshot's directory is gone (pruned, or the snapshot predates any topology) — nothing is changed then.
    /// Migration hooks are not undone: every one of them is additive or idempotent by design.
    /// </summary>
    public bool Restore(TopologySnapshot snapshot)
    {
        if (snapshot.Directory is not { } directory || !Directory.Exists(directory)) return false;

        if (!SamePath(directory, CurrentTarget()))
        {
            CopyAssets(directory);
            SwitchCurrent(directory);
        }

        if (snapshot.State is { } state) WriteState(state);
        else TryDeleteFile(_options.TopologyStateFile);

        _logger.LogInformation("Топология возвращена к {Directory}", directory);
        return true;
    }

    /// <summary>
    /// Removes release directories nobody can return to any more — everything except <paramref name="keep"/>
    /// (the live release and the one its run would roll back to) — plus leftovers of interrupted downloads.
    /// Called once a run has succeeded: until then the previous release is the way back.
    /// </summary>
    public void PruneReleases(params string?[] keep)
    {
        if (!Directory.Exists(_options.ReleasesDirectory)) return;

        var live = CurrentTarget();
        foreach (var directory in Directory.EnumerateDirectories(_options.ReleasesDirectory))
        {
            var name = Path.GetFileName(directory);
            if (!name.StartsWith(ReleasePrefix, StringComparison.Ordinal)
                && !name.StartsWith(StagingPrefix, StringComparison.Ordinal)) continue;

            if (SamePath(directory, live) || keep.Any(k => SamePath(directory, k))) continue;

            _logger.LogInformation("Удаление старого релиза топологии {Directory}", name);
            TryDelete(directory);
        }
    }

    /// <summary>Full path the <c>current</c> link points at, or null when there is no link.</summary>
    public string? CurrentTarget()
    {
        var link = _options.CurrentReleaseLink;
        var target = new FileInfo(link).LinkTarget;
        return target is null ? null : Path.GetFullPath(target, Path.GetDirectoryName(link)!);
    }

    /// <summary>
    /// Points <c>current</c> at a release directory. Atomic on Linux: a new link is created next to the old
    /// one and renamed over it, so there is no instant at which <c>current</c> is missing — deleting the old
    /// link first left a window in which a crash meant a house with no compose file at all.
    /// </summary>
    public void SwitchCurrent(string releaseDirectory)
    {
        var link = _options.CurrentReleaseLink;
        Directory.CreateDirectory(Path.GetDirectoryName(link)!);

        // Каталог вместо ссылки — так раскладывали вручную до службы обновлений; rename поверх каталога невозможен.
        if (Directory.Exists(link) && new FileInfo(link).LinkTarget is null)
            Directory.Delete(link, recursive: true);

        var temp = $"{link}.next-{Guid.NewGuid():N}";
        Directory.CreateSymbolicLink(temp, Path.GetFullPath(releaseDirectory));

        try
        {
            ReplaceLink(temp, link);
        }
        catch
        {
            TryDeleteLink(temp);
            throw;
        }
    }

    private static void ReplaceLink(string temp, string link)
    {
        if (!OperatingSystem.IsWindows())
        {
            // rename(2) заменяет существующую ссылку атомарно; File.Move сюда не годится — ссылку на каталог
            // он считает каталогом и отказывается её переносить.
            if (Rename(temp, link) != 0)
                throw new IOException(
                    $"Не удалось переключить '{link}': errno {System.Runtime.InteropServices.Marshal.GetLastPInvokeError()}");
            return;
        }

        // Windows — только машина разработчика: атомарности там не обещаем.
        if (new FileInfo(link).LinkTarget is not null) TryDeleteLink(link);
        Directory.Move(temp, link);
    }

    [System.Runtime.InteropServices.DllImport("libc", EntryPoint = "rename", SetLastError = true)]
    private static extern int Rename(string oldPath, string newPath);

    private static void TryDeleteLink(string link)
    {
        try
        {
            if (OperatingSystem.IsWindows()) Directory.Delete(link);
            else File.Delete(link);
        }
        catch (IOException)
        {
            // Висящая временная ссылка безвредна: её имя уникально, current на неё не смотрит.
        }
    }

    private void WriteState(TopologyState state)
    {
        Directory.CreateDirectory(_options.StateDirectory);
        File.WriteAllText(_options.TopologyStateFile, JsonSerializer.Serialize(state, Json));
    }

    private void TryDelete(string directory)
    {
        try
        {
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Не удалось удалить {Directory}", directory);
        }
    }

    private static void TryDeleteFile(string file)
    {
        if (File.Exists(file)) File.Delete(file);
    }

    private static bool SamePath(string? a, string? b) =>
        a is not null && b is not null
        && string.Equals(
            Path.TrimEndingDirectorySeparator(Path.GetFullPath(a)),
            Path.TrimEndingDirectorySeparator(Path.GetFullPath(b)),
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    private async Task<IReadOnlyList<string>> MergeEnvAsync(string stagedDirectory, CancellationToken ct)
    {
        var templatePath = Path.Combine(stagedDirectory, ".env.template");
        if (!File.Exists(templatePath)) return Array.Empty<string>();

        var template = await File.ReadAllTextAsync(templatePath, ct);
        var existing = File.Exists(_options.EnvFile) ? await File.ReadAllTextAsync(_options.EnvFile, ct) : "";

        var merged = EnvFileMerger.Merge(existing, template);
        if (!merged.Changed) return Array.Empty<string>();

        await File.WriteAllTextAsync(_options.EnvFile, merged.Content, ct);
        _logger.LogInformation("В .env добавлены новые ключи: {Keys}", string.Join(", ", merged.AddedKeys));
        return merged.AddedKeys;
    }

    /// <summary>Config files compose mounts from the host — part of the topology, not owner data.</summary>
    private void CopyAssets(string stagedDirectory)
    {
        var assetsRoot = Path.Combine(stagedDirectory, "assets");
        if (!Directory.Exists(assetsRoot)) return;

        foreach (var source in Directory.EnumerateFiles(assetsRoot, "*", SearchOption.AllDirectories))
        {
            var relative = Path.GetRelativePath(assetsRoot, source);
            var destination = Path.Combine(_options.InstallDirectory, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            File.Copy(source, destination, overwrite: true);
            _logger.LogInformation("Конфиг топологии обновлён: {Path}", relative);
        }
    }

    /// <summary>
    /// Declared migration steps. The vocabulary is intentionally closed — arbitrary shell would make
    /// a failed migration impossible to reason about on someone's house. Every step is idempotent, so
    /// re-running an already-applied topology is a no-op.
    /// </summary>
    private async Task RunHooksAsync(JsonElement hooks, CancellationToken ct)
    {
        foreach (var hook in hooks.EnumerateArray())
        {
            var type = hook.TryGetProperty("type", out var t) ? t.GetString() : null;
            _logger.LogInformation("Шаг миграции топологии: {Type}", type);

            switch (type)
            {
                case "create-dir":
                    Directory.CreateDirectory(
                        Path.Combine(_options.InstallDirectory, hook.GetProperty("path").GetString()!));
                    break;

                case "remove-service":
                    await RemoveServiceAsync(hook.GetProperty("name").GetString()!, ct);
                    break;

                case "rename-volume":
                    await RenameVolumeAsync(
                        hook.GetProperty("from").GetString()!, hook.GetProperty("to").GetString()!, ct);
                    break;

                case "exec-in-service":
                    await ExecInServiceAsync(
                        hook.GetProperty("service").GetString()!,
                        hook.GetProperty("command").EnumerateArray().Select(c => c.GetString()!).ToList(),
                        ct);
                    break;

                default:
                    throw new InvalidOperationException(
                        $"Неизвестный шаг миграции топологии: '{type}'. Поддерживаются create-dir, " +
                        "remove-service, rename-volume, exec-in-service.");
            }
        }
    }

    private async Task RemoveServiceAsync(string container, CancellationToken ct)
    {
        try
        {
            await _docker.Containers.StopContainerAsync(container, new ContainerStopParameters(), ct);
            await _docker.Containers.RemoveContainerAsync(container, new ContainerRemoveParameters(), ct);
        }
        catch (DockerContainerNotFoundException)
        {
            // Уже удалён — шаг идемпотентен.
        }
    }

    private async Task RenameVolumeAsync(string from, string to, CancellationToken ct)
    {
        var volumes = await _docker.Volumes.ListAsync(ct);
        if (volumes.Volumes.All(v => v.Name != from)) return; // уже перенесён
        if (volumes.Volumes.Any(v => v.Name == to)) return;

        await _docker.Volumes.CreateAsync(new VolumesCreateParameters { Name = to }, ct);

        // Копируем через одноразовый контейнер из НАШЕГО же образа: он гарантированно есть локально
        // (мы в нём и работаем) и это Debian с coreutils — тянуть отдельный busybox незачем.
        var self = await _docker.Containers.InspectContainerAsync(
            ReleaseSource.ContainerOf(ReleaseSource.SelfComponent), ct);

        // Без AutoRemove: код выхода читаем сами, а самоудаление гонялось с Wait — контейнер мог исчезнуть
        // раньше, чем его код выхода дошёл до нас.
        var helper = await _docker.Containers.CreateContainerAsync(new CreateContainerParameters
        {
            Image = self.Image,
            Entrypoint = new List<string> { "/bin/sh", "-c" },
            Cmd = new List<string> { "cp -a /from/. /to/" },
            HostConfig = new HostConfig
            {
                Binds = new List<string> { $"{from}:/from", $"{to}:/to" },
            },
        }, ct);

        long exitCode;
        try
        {
            await _docker.Containers.StartContainerAsync(helper.ID, new ContainerStartParameters(), ct);
            exitCode = (await _docker.Containers.WaitContainerAsync(helper.ID, ct)).StatusCode;
        }
        finally
        {
            await RemoveHelperAsync(helper.ID);
        }

        if (exitCode != 0)
        {
            // Недокопированный том хуже отсутствующего: повторный запуск шага увидел бы 'to' и счёл перенос
            // сделанным, а данные остались бы только в 'from'. Убираем — следующий прогон начнёт заново.
            await _docker.Volumes.RemoveAsync(to, true, CancellationToken.None);
            throw new InvalidOperationException(
                $"Перенос тома '{from}' в '{to}' не удался: копирование завершилось с кодом {exitCode}.");
        }

        _logger.LogInformation("Том '{From}' перенесён в '{To}'", from, to);
    }

    private async Task RemoveHelperAsync(string id)
    {
        try
        {
            await _docker.Containers.RemoveContainerAsync(
                id, new ContainerRemoveParameters { Force = true }, CancellationToken.None);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Не удалось удалить вспомогательный контейнер {Id}", id);
        }
    }

    private async Task ExecInServiceAsync(string container, IList<string> command, CancellationToken ct)
    {
        var exec = await _docker.Exec.ExecCreateContainerAsync(
            container, new ContainerExecCreateParameters { Cmd = command, AttachStdout = true, AttachStderr = true }, ct);

        await _docker.Exec.StartContainerExecAsync(exec.ID, ct);

        // Запуск exec отсоединённый: сразу после него команда ещё идёт, и ExitCode — ноль по умолчанию,
        // а не результат. Ждём завершения.
        var deadline = DateTimeOffset.UtcNow + HookTimeout;
        var inspect = await _docker.Exec.InspectContainerExecAsync(exec.ID, ct);
        while (inspect.Running)
        {
            if (DateTimeOffset.UtcNow >= deadline)
                throw new InvalidOperationException(
                    $"Шаг миграции в '{container}' не завершился за {HookTimeout.TotalMinutes:0} мин: {string.Join(' ', command)}");

            await Task.Delay(TimeSpan.FromMilliseconds(500), ct);
            inspect = await _docker.Exec.InspectContainerExecAsync(exec.ID, ct);
        }

        if (inspect.ExitCode != 0)
            throw new InvalidOperationException(
                $"Шаг миграции в '{container}' завершился с кодом {inspect.ExitCode}: {string.Join(' ', command)}");
    }
}
