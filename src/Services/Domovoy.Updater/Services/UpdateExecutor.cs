// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

using System.Net.Http.Json;

using Docker.DotNet;
using Docker.DotNet.Models;

using Domovoy.Updater.Configuration;
using Domovoy.Updater.Model;

using Microsoft.Extensions.Logging;

namespace Domovoy.Updater.Services;

/// <summary>
/// Carries out an update plan (roadmap Epic 3K).
///
/// <para>Order of business: preflight → backup → topology (if the plan includes it) → pull by digest
/// → recreate group by group → replace self. The updater goes last because a container cannot
/// recreate itself: the final step launches a throwaway agent from the <i>new</i> image that waits
/// for this one to die and brings it back.</para>
///
/// <para>Progress is written to <c>state/current-run.json</c> on the host, not held in memory,
/// because the api-gateway and the WebUI are recreated near the end — the browser <i>will</i> lose
/// its connection mid-flight, and must be able to pick the story back up on reconnect.</para>
///
/// <para>One operation at a time: an update and a rollback share one gate, and a second request while it is
/// held is refused before anything starts — two compose processes rewriting one house is not a scenario
/// worth supporting.</para>
///
/// <para>Every run carries its own snapshot (pins + topology, taken at preflight). Rolling back a run returns
/// to that run's snapshot, and a run that fails half-way restores it by itself, so a failure never leaves
/// the new topology and half the groups recreated behind.</para>
/// </summary>
public sealed class UpdateExecutor
{
    /// <summary>
    /// The db-gateway route that takes a backup. A constant rather than a literal at the call site because
    /// <c>UpdaterBackupRouteTests</c> checks it against the routes the DbGateway actually declares: a typo
    /// here is a 404 swallowed as a warning, i.e. the pre-update safety backup silently not happening.
    /// </summary>
    public const string BackupRunPath = "/api/backup/run";

    /// <summary>What the owner hears when an update or a rollback is already in progress.</summary>
    public const string BusyMessage = "Обновление или откат уже выполняется.";

    /// <summary>The updater's own container — also its compose service and pin key.</summary>
    private static readonly string SelfContainer = ReleaseSource.ContainerOf(ReleaseSource.SelfComponent);

    private readonly UpdaterOptions _options;
    private readonly DockerInventory _inventory;
    private readonly TopologyManager _topology;
    private readonly ComposeRunner _compose;
    private readonly IReleaseTrustPolicy _trust;
    private readonly IHttpClientFactory _httpFactory;
    private readonly IDockerClient _docker;
    private readonly UpdateRunStore _runs;
    private readonly ILogger<UpdateExecutor> _logger;

    private readonly SemaphoreSlim _gate = new(1, 1);

    public UpdateExecutor(
        UpdaterOptions options,
        DockerInventory inventory,
        TopologyManager topology,
        ComposeRunner compose,
        IReleaseTrustPolicy trust,
        IHttpClientFactory httpFactory,
        IDockerClient docker,
        UpdateRunStore runs,
        ILogger<UpdateExecutor> logger)
    {
        _options = options;
        _inventory = inventory;
        _topology = topology;
        _compose = compose;
        _trust = trust;
        _httpFactory = httpFactory;
        _docker = docker;
        _runs = runs;
        _logger = logger;
    }

    /// <summary>Last known run state — what the UI polls while it reconnects.</summary>
    public UpdateRunState? GetCurrentRun() => _runs.GetCurrent();

    public IReadOnlyList<UpdateRunState> GetHistory() => _runs.GetHistory();

    /// <summary>An update or a rollback holds the gate right now.</summary>
    public bool IsBusy => _gate.CurrentCount == 0;

    /// <summary>
    /// Starts applying a plan in the background and returns its task, or null when another operation holds
    /// the gate. The gate is taken here, synchronously — so the caller knows the answer before it replies.
    /// </summary>
    public Task<UpdateRunState>? TryStartApply(UpdatePlan plan, UpdateCatalogSnapshot catalog, bool backupFirst) =>
        TryStart(() => RunAsync(plan, catalog, backupFirst, CancellationToken.None));

    /// <summary>Starts rolling back <paramref name="target"/>; null when another operation holds the gate.</summary>
    public Task<UpdateRunState>? TryStartRollback(UpdateRunState target) =>
        TryStart(() => RollbackCoreAsync(target, CancellationToken.None));

    /// <summary>Applies a plan and waits for it. Throws <see cref="UpdateBusyException"/> when busy.</summary>
    public Task<UpdateRunState> ApplyAsync(
        UpdatePlan plan, UpdateCatalogSnapshot catalog, bool backupFirst, CancellationToken ct) =>
        TryStart(() => RunAsync(plan, catalog, backupFirst, ct)) ?? throw new UpdateBusyException();

    /// <summary>Rolls back the last successful run and waits for it.</summary>
    public Task<UpdateRunState> RollbackAsync(CancellationToken ct)
    {
        var target = FindRollbackTarget()
            ?? throw new InvalidOperationException("Нет успешного обновления, к которому можно откатиться.");
        return TryStart(() => RollbackCoreAsync(target, ct)) ?? throw new UpdateBusyException();
    }

    /// <summary>The run a rollback undoes: the last successful one, or null when there is none.</summary>
    public UpdateRunState? FindRollbackTarget() => GetHistory().LastOrDefault(r => r.Status == "ok");

    private Task<UpdateRunState>? TryStart(Func<Task<UpdateRunState>> operation)
    {
        if (!_gate.Wait(0)) return null;

        return Task.Run(async () =>
        {
            try
            {
                return await operation();
            }
            finally
            {
                _gate.Release();
            }
        });
    }

    private async Task<UpdateRunState> RunAsync(
        UpdatePlan plan, UpdateCatalogSnapshot catalog, bool backupFirst, CancellationToken ct)
    {
        var run = new UpdateRunState
        {
            Id = NewRunId(),
            StartedAt = DateTimeOffset.UtcNow,
            Channel = catalog.Channel,
            Status = "running",
            Plan = plan.All.ToList(),
            Previous = plan.All.ToDictionary(p => p.Component, p => p.FromVersion),
        };
        Persist(run);

        // Что прогон уже успел изменить — от этого зависит, что восстанавливать при сбое.
        var pinsTouched = false;
        var topologyTouched = false;
        var recreated = new List<string>();

        try
        {
            // --- preflight -------------------------------------------------------------
            run = Step(run, "preflight", "running");

            var candidates = plan.All
                .Select(p => new AvailableComponent(
                    p.Component, p.Repository, "", p.Digest, p.ToVersion,
                    new ComponentDeps { Component = p.Component, Container = p.Container, Version = p.ToVersion }))
                .ToList();

            var verdict = _trust.Verify(candidates);
            if (!verdict.Trusted)
                throw new InvalidOperationException($"Источник обновления отклонён: {verdict.Reason}");

            if (!await _inventory.IsAvailableAsync(ct))
                throw new InvalidOperationException("Docker недоступен — обновление невозможно.");

            EnsureDiskSpace();
            run = run with { Snapshot = TakeSnapshot() };
            run = Step(run, "preflight", "ok");

            // --- бэкап -----------------------------------------------------------------
            if (backupFirst)
            {
                run = Step(run, "backup", "running");
                var (file, failure) = await RequestBackupAsync(ct);
                run = run with { BackupFile = file };
                run = Step(run, "backup", file is null ? "skipped" : "ok", file ?? failure);
            }
            else
            {
                run = Step(run, "backup", "skipped", "отключено настройкой");
            }

            // --- топология -------------------------------------------------------------
            var topologyMove = plan.All.FirstOrDefault(p => p.Component == ReleaseSource.TopologyComponent);
            if (topologyMove is not null)
            {
                run = Step(run, "topology", "running", $"{topologyMove.FromVersion} → {topologyMove.ToVersion}");

                var version = ParseMajor(topologyMove.ToVersion);
                var staged = await _topology.StageAsync(topologyMove.Digest, topologyMove.ToVersion, ct);

                topologyTouched = true;
                var addedKeys = await _topology.ApplyAsync(
                    staged, version, topologyMove.Digest, topologyMove.ToVersion, ct);

                run = run with
                {
                    TopologyFrom = run.Snapshot!.Topology?.State?.Version,
                    TopologyTo = version,
                    EnvKeysAdded = addedKeys.ToList(),
                };
                run = Step(run, "topology", "ok",
                    addedKeys.Count > 0 ? $"в .env добавлены ключи: {string.Join(", ", addedKeys)}" : null);
            }

            // --- pull ------------------------------------------------------------------
            var images = plan.All.Where(p => p.Component != ReleaseSource.TopologyComponent).ToList();
            foreach (var move in images)
            {
                run = Step(run, $"pull:{move.Component}", "running", move.ToVersion);
                await _inventory.PullAsync(move.Repository, move.Digest, ct);
                run = Step(run, $"pull:{move.Component}", "ok");
            }

            // --- пересоздание по группам ------------------------------------------------
            var pins = new Dictionary<string, string>(_compose.ReadPins());
            var selfMove = images.FirstOrDefault(p => p.Component == ReleaseSource.SelfComponent);

            foreach (var group in plan.Groups)
            {
                var members = group.Members
                    .Where(m => m.Component != ReleaseSource.TopologyComponent)
                    .Where(m => m.Component != ReleaseSource.SelfComponent)
                    .ToList();

                if (members.Count == 0) continue;

                var label = string.Join(", ", members.Select(m => m.Component));
                run = Step(run, $"recreate:{label}", "running",
                    group.Atomic ? "атомарная группа — промежуточное состояние несовместимо" : null);

                foreach (var m in members)
                    pins[m.Container] = $"{ReleaseSource.Registry}/{m.Repository}@{m.Digest}";

                pinsTouched = true;
                await _compose.WritePinsAsync(pins, ct);

                // Атомарная группа поднимается одной командой: compose пересоздаёт её разом. После смены
                // топологии — вместе с зависимостями: новая инфраструктура и init-шаги идут первыми.
                var containers = members.Select(m => m.Container).ToList();
                recreated.AddRange(containers);
                await _compose.UpAsync(containers, ct, withDependencies: topologyMove is not null);

                // `up -d` возвращается, едва контейнер стартовал; упавший на первой секунде сервис компоуз
                // не заметит. Группа считается обновлённой, только когда её контейнеры работают.
                await WaitRunningAsync(containers, ct);

                run = Step(run, $"recreate:{label}", "ok");
            }

            // Топология могла добавить или убрать сервис — сводим стек целиком.
            if (topologyMove is not null)
            {
                run = Step(run, "converge", "running");
                await _compose.UpAllExceptAsync(SelfContainer, ct);
                run = Step(run, "converge", "ok");
            }

            // Прогон удался: путь назад — каталог из снимка, всё старее него больше не нужно.
            _topology.PruneReleases(run.Snapshot!.Topology?.Directory);

            // --- самообновление ---------------------------------------------------------
            if (selfMove is not null)
            {
                pins[selfMove.Container] = $"{ReleaseSource.Registry}/{selfMove.Repository}@{selfMove.Digest}";
                pinsTouched = true;
                await _compose.WritePinsAsync(pins, ct);

                run = Step(run, "self-update", "running", "запуск одноразового агента");
                run = run with { Status = "ok", FinishedAt = DateTimeOffset.UtcNow };
                Persist(run);
                Archive(run);

                await LaunchSelfReplaceAgentAsync(
                    selfMove.Container,
                    pins[selfMove.Container],
                    run.Snapshot!.Pins?.GetValueOrDefault(selfMove.Container),
                    run.Id,
                    selfMove.ToVersion,
                    ct);
                return run;
            }

            run = run with { Status = "ok", FinishedAt = DateTimeOffset.UtcNow };
            Persist(run);
            Archive(run);
            return run;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Обновление прервано");
            run = FailRunningSteps(run) with
            {
                Status = "error",
                Error = ex is ComposeException compose ? compose.Output : ex.Message,
            };

            if (run.Snapshot is { } snapshot && (pinsTouched || topologyTouched))
                run = await RestoreSnapshotAsync(run, snapshot, topologyTouched, recreated);

            run = run with { FinishedAt = DateTimeOffset.UtcNow };
            Persist(run);
            Archive(run);
            return run;
        }
    }

    /// <summary>
    /// Undoes a failed run: its pins and topology go back to the snapshot and what it recreated is brought
    /// back on the previous images (which are still on disk). Best effort — a failure here is recorded in the
    /// run, not thrown: the run has already failed, and the owner needs to see both facts.
    /// </summary>
    private async Task<UpdateRunState> RestoreSnapshotAsync(
        UpdateRunState run, RunSnapshot snapshot, bool topologyTouched, IReadOnlyCollection<string> recreated)
    {
        run = Step(run, "restore", "running", "возврат к состоянию до прогона");
        try
        {
            await _compose.RestorePinsAsync(snapshot.Pins, CancellationToken.None);

            var topologyNote = "";
            if (topologyTouched && snapshot.Topology is { } topology && !_topology.Restore(topology))
                topologyNote = "; каталог прежней топологии не найден — топология осталась новой";

            if (topologyTouched)
                await _compose.UpAllExceptAsync(SelfContainer, CancellationToken.None);
            else if (recreated.Count > 0)
                await _compose.UpAsync(recreated, CancellationToken.None);

            return Step(run, "restore", "ok", "возвращено состояние до прогона" + topologyNote);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Не удалось вернуть дом к состоянию до прогона");
            return Step(run, "restore", "error",
                ex is ComposeException compose ? compose.Output : ex.Message);
        }
    }

    /// <summary>
    /// Returns the house to the snapshot of <paramref name="target"/>: its pins, its topology, converge. The
    /// images are still on disk, so this downloads nothing.
    /// </summary>
    private async Task<UpdateRunState> RollbackCoreAsync(UpdateRunState target, CancellationToken ct)
    {
        var run = new UpdateRunState
        {
            Id = NewRunId(),
            StartedAt = DateTimeOffset.UtcNow,
            Channel = target.Channel,
            Status = "running",
            RollbackOf = target.Id,
        };
        Persist(run);

        try
        {
            run = Step(run, "rollback:pins", "running");
            var selfPinBefore = _compose.ReadPins().GetValueOrDefault(SelfContainer);

            if (target.Snapshot is { } snapshot)
                await _compose.RestorePinsAsync(snapshot.Pins, ct);
            else
                _compose.RestoreLegacyRollbackPins(); // прогон записан версией без снимков

            var selfPinAfter = _compose.ReadPins().GetValueOrDefault(SelfContainer);
            run = Step(run, "rollback:pins", "ok");

            if (target.Snapshot?.Topology is { } topology && target.TopologyTo is not null)
            {
                run = Step(run, "rollback:topology", "running",
                    $"→ {topology.State?.Release ?? topology.State?.Version.ToString() ?? "прежняя"}");
                run = _topology.Restore(topology)
                    ? Step(run, "rollback:topology", "ok")
                    : Step(run, "rollback:topology", "skipped", "каталог предыдущего релиза не найден");
            }
            else if (target.Snapshot is null && target.TopologyFrom is { } previousTopology)
            {
                // Старая раскладка: каталоги по мажорной версии, без записанного пути.
                run = Step(run, "rollback:topology", "running", $"→ v{previousTopology}");
                var directory = Path.Combine(_options.ReleasesDirectory, $"topology-{previousTopology}");
                if (Directory.Exists(directory))
                {
                    _topology.SwitchCurrent(directory);
                    run = Step(run, "rollback:topology", "ok");
                }
                else
                {
                    run = Step(run, "rollback:topology", "skipped", "каталог предыдущего релиза не найден");
                }
            }

            run = Step(run, "rollback:converge", "running");
            await _compose.UpAllExceptAsync(SelfContainer, ct);
            await WaitRunningAsync(
                target.Plan
                    .Where(p => p.Component is not (ReleaseSource.TopologyComponent or ReleaseSource.SelfComponent))
                    .Select(p => p.Container)
                    .ToList(),
                ct);
            run = Step(run, "rollback:converge", "ok");

            // Свой пин сдвинулся — как и при обновлении, себя пересоздаёт агент, переживающий этот контейнер.
            var selfMoves = selfPinAfter is not null && selfPinAfter != selfPinBefore;
            if (selfMoves) run = Step(run, "self-rollback", "running", "запуск одноразового агента");

            run = run with { Status = "rolled-back", FinishedAt = DateTimeOffset.UtcNow };
            Persist(run);
            Archive(run);

            if (selfMoves)
                await LaunchSelfReplaceAgentAsync(SelfContainer, selfPinAfter!, selfPinBefore, run.Id, "прежнюю версию", ct);

            return run;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Откат не удался");
            run = FailRunningSteps(run) with
            {
                Status = "error",
                Error = ex is ComposeException compose ? compose.Output : ex.Message,
                FinishedAt = DateTimeOffset.UtcNow,
            };
            Persist(run);
            Archive(run);
            return run;
        }
    }

    // ---------------------------------------------------------------- шаги

    private RunSnapshot TakeSnapshot() => new()
    {
        Pins = File.Exists(_options.PinnedFile) ? new Dictionary<string, string>(_compose.ReadPins()) : null,
        Topology = _topology.Snapshot(),
    };

    private Task WaitRunningAsync(IReadOnlyCollection<string> containers, CancellationToken ct) =>
        containers.Count == 0
            ? Task.CompletedTask
            : ContainerReadiness.WaitAsync(
                ContainerReadiness.ProbeOf(_docker),
                containers,
                TimeSpan.FromSeconds(Math.Max(1, _options.ContainerStartTimeoutSeconds)),
                ContainerReadiness.DefaultPollInterval,
                ct);

    /// <summary>
    /// Returns the backup file, or the reason there is none. The reason goes into the run's step detail:
    /// a bare "skipped" hid that every backup on a fresh Linux host was failing on directory permissions.
    /// </summary>
    private async Task<(string? File, string? Failure)> RequestBackupAsync(CancellationToken ct)
    {
        try
        {
            var http = _httpFactory.CreateClient(nameof(UpdateExecutor));
            var response = await http.PostAsync(
                $"{_options.DbGatewayBaseUrl.TrimEnd('/')}{BackupRunPath}?reason=pre-update", null, ct);

            if (!response.IsSuccessStatusCode)
            {
                _logger.LogWarning("Бэкап перед обновлением не создан: {Status}", response.StatusCode);
                return (null, $"бэкап не создан: db-gateway ответил {(int)response.StatusCode}");
            }

            var payload = await response.Content.ReadFromJsonAsync<BackupRunDto>(cancellationToken: ct);
            return payload?.File is { } file ? (file, null) : (null, "бэкап не создан: пустой ответ db-gateway");
        }
        catch (Exception ex)
        {
            // Бэкап — страховка, а не условие. Если db-gateway недоступен, честнее сказать об этом
            // в журнале прогона, чем отменить обновление, которое владелец сознательно запустил.
            _logger.LogWarning(ex, "Бэкап перед обновлением не создан");
            return (null, $"бэкап не создан: {ex.Message}");
        }
    }

    private void EnsureDiskSpace()
    {
        try
        {
            var drive = new DriveInfo(Path.GetPathRoot(_options.InstallDirectory) ?? "/");
            const long required = 2L * 1024 * 1024 * 1024; // образы Domovoy в сумме заметно меньше 2 ГБ
            if (drive.AvailableFreeSpace < required)
                throw new InvalidOperationException(
                    $"На диске меньше 2 ГБ свободного места ({drive.AvailableFreeSpace / 1024 / 1024} МБ) — " +
                    "обновление может не завершиться.");
        }
        catch (Exception ex) when (ex is not InvalidOperationException)
        {
            _logger.LogDebug(ex, "Не удалось оценить свободное место — проверка пропущена");
        }
    }

    /// <summary>
    /// Launches a one-shot container from the NEW updater image that replaces this one.
    /// A container genuinely cannot recreate itself — the moment it stops, whatever it was running
    /// stops too — so the last step has to be delegated to a process that outlives it. The agent is told
    /// which image to return to if the new one does not come up, and which run to record the outcome in.
    /// </summary>
    private async Task LaunchSelfReplaceAgentAsync(
        string container, string image, string? previousImage, string runId, string versionLabel, CancellationToken ct)
    {
        var self = await _docker.Containers.InspectContainerAsync(container, ct);

        // Пина могло не быть (дом, ни разу не обновлявшийся службой): тогда возвращаться — к образу, из
        // которого запущен этот контейнер. Он есть локально, пока контейнер не удалён и образ не вычищен.
        var fallback = previousImage ?? self.Image;

        var agent = await _docker.Containers.CreateContainerAsync(new CreateContainerParameters
        {
            Image = image,
            Name = $"domovoy-updater-self-replace-{DateTime.UtcNow:HHmmss}",
            Env = new List<string>
            {
                $"UPDATES__INSTALLDIRECTORY={_options.InstallDirectory}",
                $"UPDATES__DBGATEWAYBASEURL={_options.DbGatewayBaseUrl}",
                $"UPDATES__CONTAINERSTARTTIMEOUTSECONDS={_options.ContainerStartTimeoutSeconds}",
            },
            Cmd = SelfReplaceAgent.Arguments(container, runId, fallback),
            HostConfig = new HostConfig
            {
                // Тот же сокет и тот же каталог установки, что у основного контейнера: агенту нужно
                // ровно то же окружение, чтобы выполнить одну команду compose. Вывод агента остаётся
                // в state/self-replace.log, поэтому самоудаление ничего не уносит.
                Binds = self.HostConfig.Binds,
                AutoRemove = true,
                NetworkMode = self.HostConfig.NetworkMode,
            },
        }, ct);

        await _docker.Containers.StartContainerAsync(agent.ID, new ContainerStartParameters(), ct);
        _logger.LogWarning(
            "Запущен агент самообновления — этот контейнер сейчас будет заменён на {Version}", versionLabel);
    }

    internal static int ParseMajor(string version) =>
        int.TryParse(version.Split('.', '-')[0], out var v) ? v : 1;

    private static string NewRunId() => Guid.NewGuid().ToString("N")[..12];

    /// <summary>Marks whatever step was in flight when the run broke as failed — the UI shows where it stopped.</summary>
    private static UpdateRunState FailRunningSteps(UpdateRunState run) => run with
    {
        Steps = run.Steps.Select(s => s.Status == "running" ? s with { Status = "error" } : s).ToList(),
    };

    private UpdateRunState Step(UpdateRunState run, string name, string status, string? detail = null)
    {
        var updated = UpdateRunStore.WithStep(run, name, status, detail);
        Persist(updated);
        return updated;
    }

    private void Persist(UpdateRunState run) => _runs.Persist(run);

    private void Archive(UpdateRunState run) => _runs.Archive(run);

    private sealed record BackupRunDto(string? File);
}

/// <summary>An update or a rollback is already running; the request was refused before anything started.</summary>
public sealed class UpdateBusyException : InvalidOperationException
{
    public UpdateBusyException() : base(UpdateExecutor.BusyMessage)
    {
    }
}
