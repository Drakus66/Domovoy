// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

using System.Net;

using Docker.DotNet.Models;

using Domovoy.Updater.Configuration;
using Domovoy.Updater.Model;
using Domovoy.Updater.Services;

using Microsoft.Extensions.Logging.Abstractions;

using Xunit;

namespace Domovoy.IntegrationTests;

/// <summary>
/// The update service's ways back (roadmap Epic 3K): release directories that a patch update cannot pull
/// out from under <c>current</c>, an atomic switch of <c>current</c>, snapshots a failed run returns to,
/// waiting until a recreated container actually runs, one operation at a time, and the self-replace agent's
/// command line. Everything here is reachable without Docker; what needs symlinks is skipped where the OS
/// does not allow creating them (Windows without developer mode) and runs in CI on Linux.
/// </summary>
public class TopologyReleaseDirectoryTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "domovoy-topology-" + Guid.NewGuid().ToString("N"));

    private UpdaterOptions Options => new() { InstallDirectory = _root, DockerSocket = "http://127.0.0.1:1" };

    private TopologyManager Manager(HttpMessageHandler? registry = null) => new(
        Options,
        new RegistryClient(new HttpClient(registry ?? new FailingHandler()), NullLogger<RegistryClient>.Instance),
        UpdaterDocker.CreateClient(Options),
        NullLogger<TopologyManager>.Instance);

    [Fact]
    public void ReleaseDirectory_IsPerFullRelease_AndStaysInsideReleases()
    {
        var manager = Manager();

        // Патч-релиз — свой каталог: каталог по мажору (topology-11) был тем самым, на который смотрел current.
        Assert.NotEqual(manager.ReleaseDirectoryFor("11.0.57"), manager.ReleaseDirectoryFor("11.0.58"));
        Assert.Equal("topology-11.0.57", Path.GetFileName(manager.ReleaseDirectoryFor("11.0.57")));
        Assert.Equal("topology-3.0.57-dev", Path.GetFileName(manager.ReleaseDirectoryFor("3.0.57-dev")));

        var hostile = manager.ReleaseDirectoryFor("../../etc");
        Assert.Equal(Path.Combine(_root, "releases"), Path.GetDirectoryName(hostile));
    }

    [SymlinkFact]
    public void SwitchCurrent_ReplacesTheLink_EvenADanglingOne_AndLeavesNoTemporaryLinks()
    {
        var manager = Manager();
        var a = Release("topology-1.0.0");
        var b = Release("topology-1.0.1");

        manager.SwitchCurrent(a);
        Assert.Equal(Path.GetFullPath(a), manager.CurrentTarget());

        // Ссылка, чей каталог исчез: File.Exists/Directory.Exists её не видят, а прежний код из-за этого падал.
        Directory.Delete(a, recursive: true);
        manager.SwitchCurrent(b);

        Assert.Equal(Path.GetFullPath(b), manager.CurrentTarget());
        Assert.Empty(Directory.EnumerateFileSystemEntries(_root, "current.next-*"));
    }

    [SymlinkFact]
    public async Task Restore_ReturnsCurrent_TheShippedConfigs_AndTheRecordedState()
    {
        var manager = Manager();
        var a = Release("topology-3.0.1", prometheus: "a");
        var b = Release("topology-4.0.0", prometheus: "b");

        await manager.ApplyAsync(a, 3, "sha256:a", "3.0.1", CancellationToken.None);
        var snapshot = manager.Snapshot();
        await manager.ApplyAsync(b, 4, "sha256:b", "4.0.0", CancellationToken.None);
        Assert.Equal("b", File.ReadAllText(Path.Combine(_root, "prometheus.yaml")));

        Assert.True(manager.Restore(snapshot));

        Assert.Equal(Path.GetFullPath(a), manager.CurrentTarget());
        Assert.Equal("a", File.ReadAllText(Path.Combine(_root, "prometheus.yaml")));
        var state = manager.GetApplied();
        Assert.Equal("3.0.1", state?.Release);
        Assert.Equal(Path.GetFullPath(a), state?.Directory);
    }

    [SymlinkFact]
    public async Task Restore_ToAMissingDirectory_ChangesNothing()
    {
        var manager = Manager();
        var b = Release("topology-4.0.0");
        await manager.ApplyAsync(b, 4, "sha256:b", "4.0.0", CancellationToken.None);

        var gone = new TopologySnapshot(Path.Combine(_root, "releases", "topology-3.0.1"), null);

        Assert.False(manager.Restore(gone));
        Assert.Equal(Path.GetFullPath(b), manager.CurrentTarget());
        Assert.Equal("4.0.0", manager.GetApplied()?.Release);
    }

    [SymlinkFact]
    public async Task InterruptedDownload_OfTheLiveRelease_LeavesItIntact()
    {
        // Прежде каталог релиза удалялся до скачивания: оборванная загрузка патча оставляла current
        // смотреть в пустоту, а откату было некуда вернуться.
        var manager = Manager(new FailingHandler());
        var live = Release("topology-11.0.57");
        await manager.ApplyAsync(live, 11, "sha256:live", "11.0.57", CancellationToken.None);

        await Assert.ThrowsAnyAsync<Exception>(() => manager.StageAsync("sha256:next", "11.0.57", CancellationToken.None));
        await Assert.ThrowsAnyAsync<Exception>(() => manager.StageAsync("sha256:next", "11.0.58", CancellationToken.None));

        Assert.True(File.Exists(Path.Combine(live, "docker-compose.yml")));
        Assert.False(Directory.Exists(manager.ReleaseDirectoryFor("11.0.58")));
        Assert.Empty(Directory.EnumerateDirectories(Path.Combine(_root, "releases"), ".staging-*"));
    }

    [SymlinkFact]
    public void Prune_KeepsTheLiveAndTheRollbackRelease_AndRemovesTheRest()
    {
        var manager = Manager();
        var oldest = Release("topology-1.0.0");
        var previous = Release("topology-2.0.0");
        var live = Release("topology-3.0.0");
        var leftover = Directory.CreateDirectory(Path.Combine(_root, "releases", ".staging-abc")).FullName;
        var foreign = Directory.CreateDirectory(Path.Combine(_root, "releases", "owner-notes")).FullName;
        manager.SwitchCurrent(live);

        manager.PruneReleases(previous);

        Assert.False(Directory.Exists(oldest));
        Assert.False(Directory.Exists(leftover));
        Assert.True(Directory.Exists(previous));
        Assert.True(Directory.Exists(live));
        Assert.True(Directory.Exists(foreign)); // не наше — не трогаем
    }

    private string Release(string name, string? prometheus = null)
    {
        var directory = Path.Combine(_root, "releases", name);
        Directory.CreateDirectory(directory);
        File.WriteAllText(Path.Combine(directory, "docker-compose.yml"), "services: {}\n");

        if (prometheus is not null)
        {
            Directory.CreateDirectory(Path.Combine(directory, "assets"));
            File.WriteAllText(Path.Combine(directory, "assets", "prometheus.yaml"), prometheus);
        }

        return directory;
    }

    public void Dispose()
    {
        if (!Directory.Exists(_root)) return;

        // Ссылку удаляем как ссылку, чтобы рекурсивное удаление не пошло по ней.
        var current = Path.Combine(_root, "current");
        if (new FileInfo(current).LinkTarget is not null)
        {
            if (OperatingSystem.IsWindows()) Directory.Delete(current);
            else File.Delete(current);
        }

        Directory.Delete(_root, recursive: true);
    }

    private sealed class FailingHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            throw new HttpRequestException("сеть оборвалась", null, HttpStatusCode.ServiceUnavailable);
    }
}

/// <summary>A fact that needs symlinks: skipped where the OS refuses to create them for this user.</summary>
public sealed class SymlinkFactAttribute : FactAttribute
{
    private static readonly Lazy<bool> Supported = new(() =>
    {
        var probe = Path.Combine(Path.GetTempPath(), "domovoy-symlink-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(probe);
            var link = Directory.CreateSymbolicLink(probe + ".link", probe);
            link.Delete();
            return true;
        }
        catch (Exception)
        {
            return false;
        }
        finally
        {
            if (Directory.Exists(probe)) Directory.Delete(probe);
        }
    });

    public SymlinkFactAttribute()
    {
        if (!Supported.Value) Skip = "ОС не даёт создавать символические ссылки (Windows без режима разработчика).";
    }
}

/// <summary>
/// <c>compose up -d</c> returns once a container has started; the update waits until it actually runs.
/// </summary>
public class ContainerReadinessTests
{
    private static readonly TimeSpan Fast = TimeSpan.FromMilliseconds(5);

    [Fact]
    public void Evaluate_ReadsTheStatesThatMatter()
    {
        Assert.Equal(ReadinessVerdict.Pending, ContainerReadiness.Evaluate(null).Verdict);
        Assert.Equal(ReadinessVerdict.Ready, ContainerReadiness.Evaluate(Running()).Verdict);
        Assert.Equal(ReadinessVerdict.Ready, ContainerReadiness.Evaluate(Running(health: "healthy")).Verdict);
        Assert.Equal(ReadinessVerdict.Pending, ContainerReadiness.Evaluate(Running(health: "starting")).Verdict);
        Assert.Equal(ReadinessVerdict.Failed, ContainerReadiness.Evaluate(Running(health: "unhealthy")).Verdict);
        Assert.Equal(ReadinessVerdict.Pending,
            ContainerReadiness.Evaluate(new ContainerState { Status = "restarting", Running = true, Restarting = true }).Verdict);
        Assert.Equal(ReadinessVerdict.Pending,
            ContainerReadiness.Evaluate(new ContainerState { Status = "exited", ExitCode = 1 }).Verdict);
        Assert.Equal(ReadinessVerdict.Failed,
            ContainerReadiness.Evaluate(new ContainerState { Status = "dead", Dead = true }).Verdict);
    }

    [Fact]
    public async Task WithAHealthcheck_ReadyOnceHealthy()
    {
        var looks = new Queue<ContainerState?>(new[] { Running(health: "starting"), Running(health: "healthy") });

        await ContainerReadiness.WaitAsync(
            (_, _) => Task.FromResult(looks.Dequeue()), new[] { "db-gateway" }, TimeSpan.FromSeconds(5), Fast, CancellationToken.None);

        Assert.Empty(looks);
    }

    [Fact]
    public async Task WithoutAHealthcheck_NeedsTwoLooksAtTheSameStart()
    {
        // Один взгляд на падающий по кругу контейнер может попасть в секунду, когда он «работает».
        var looks = new Queue<ContainerState?>(new[]
        {
            Running(started: "t1"), Running(started: "t2"), Running(started: "t2"),
        });

        await ContainerReadiness.WaitAsync(
            (_, _) => Task.FromResult(looks.Dequeue()), new[] { "db-gateway" }, TimeSpan.FromSeconds(5), Fast, CancellationToken.None);

        Assert.Empty(looks);
    }

    [Fact]
    public async Task Unhealthy_FailsTheStep_WithoutWaitingForTheTimeout()
    {
        var ex = await Assert.ThrowsAsync<ComposeException>(() => ContainerReadiness.WaitAsync(
            (_, _) => Task.FromResult<ContainerState?>(Running(health: "unhealthy")),
            new[] { "db-gateway" }, TimeSpan.FromMinutes(5), Fast, CancellationToken.None));

        Assert.Contains("db-gateway", ex.Output);
    }

    [Fact]
    public async Task ACrashLoop_FailsAtTheTimeout_NamingTheContainer()
    {
        var ex = await Assert.ThrowsAsync<ComposeException>(() => ContainerReadiness.WaitAsync(
            (_, _) => Task.FromResult<ContainerState?>(new ContainerState { Status = "restarting", Restarting = true, ExitCode = 139 }),
            new[] { "automation-service" }, TimeSpan.FromMilliseconds(50), Fast, CancellationToken.None));

        Assert.Contains("automation-service", ex.Output);
        Assert.Contains("139", ex.Output);
    }

    private static ContainerState Running(string? health = null, string started = "t0") => new()
    {
        Status = "running",
        Running = true,
        StartedAt = started,
        Health = health is null ? null : new Health { Status = health },
    };
}

/// <summary>The run journal: amended in place, so the self-replace agent can record how the last step went.</summary>
public class UpdateRunStoreTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "domovoy-runs-" + Guid.NewGuid().ToString("N"));

    private UpdateRunStore Store() =>
        new(new UpdaterOptions { InstallDirectory = _root }, NullLogger<UpdateRunStore>.Instance);

    [Fact]
    public void Archive_ReplacesTheEntryOfTheSameRun_InPlace()
    {
        var store = Store();
        store.Archive(new UpdateRunState { Id = "a", Status = "ok" });
        store.Archive(new UpdateRunState { Id = "b", Status = "ok" });
        store.Archive(new UpdateRunState { Id = "a", Status = "error" });

        Assert.Equal(new[] { "a:error", "b:ok" }, store.GetHistory().Select(r => $"{r.Id}:{r.Status}"));
    }

    [Fact]
    public void Amend_RewritesTheCurrentRunAndItsHistoryEntry()
    {
        var store = Store();
        var run = UpdateRunStore.WithStep(new UpdateRunState { Id = "a", Status = "ok" }, "self-update", "running");
        store.Persist(run);
        store.Archive(run);

        Assert.True(store.Amend("a", r => UpdateRunStore.WithStep(r, "self-update", "error") with { Status = "error" }));

        Assert.Equal("error", store.GetCurrent()?.Status);
        Assert.Equal("error", Assert.Single(store.GetHistory()).Status);
        Assert.Equal("error", Assert.Single(store.GetCurrent()!.Steps).Status);
        Assert.False(store.Amend("missing", r => r));
    }

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }
}

/// <summary>The agent's command line — including the one an older updater passes.</summary>
public class SelfReplaceAgentArgumentsTests
{
    [Fact]
    public void RoundTrips()
    {
        var args = SelfReplaceAgent.Arguments("domovoy-updater", "run42", "ghcr.io/x/updater@sha256:old");

        Assert.Equal(
            new SelfReplaceAgent.Request("domovoy-updater", "run42", "ghcr.io/x/updater@sha256:old"),
            SelfReplaceAgent.Parse(args));
    }

    [Fact]
    public void AnOlderUpdater_PassesOnlyTheContainer()
    {
        Assert.Equal(
            new SelfReplaceAgent.Request("domovoy-updater", null, null),
            SelfReplaceAgent.Parse(new[] { "--self-replace", "domovoy-updater" }));
    }

    [Fact]
    public void NotAnAgent_ParsesToNull()
    {
        Assert.Null(SelfReplaceAgent.Parse(new[] { "--install" }));
        Assert.Null(SelfReplaceAgent.Parse(new[] { "--self-replace" }));
    }
}

/// <summary>
/// One operation at a time: while an update runs, a second update and a rollback are refused up front —
/// a rollback used to start a second compose next to the running update, and a second apply answered
/// "started" while its refusal went only to the log.
/// </summary>
public class UpdateExecutorGateTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "domovoy-gate-" + Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task WhileARunHoldsTheGate_UpdateAndRollbackAreRefused()
    {
        var options = new UpdaterOptions { InstallDirectory = _root, DockerSocket = "http://127.0.0.1:1" };
        using var docker = UpdaterDocker.CreateClient(options);
        var trust = new BlockingTrust();

        var executor = new UpdateExecutor(
            options,
            new DockerInventory(docker, NullLogger<DockerInventory>.Instance),
            new TopologyManager(options, new RegistryClient(new HttpClient(), NullLogger<RegistryClient>.Instance),
                docker, NullLogger<TopologyManager>.Instance),
            new ComposeRunner(options, NullLogger<ComposeRunner>.Instance),
            trust,
            new PlainHttpFactory(),
            docker,
            new UpdateRunStore(options, NullLogger<UpdateRunStore>.Instance),
            NullLogger<UpdateExecutor>.Instance);

        var plan = new UpdatePlan
        {
            Groups = new[]
            {
                new UpdateGroup(new[]
                {
                    new PlannedUpdate("db-gateway", "db-gateway", "1.0.0", "1.0.1",
                        "drakus66/domovoy-db-gateway", "sha256:new", "запрошено обновление"),
                }, Atomic: false),
            },
        };
        var catalog = new UpdateCatalogSnapshot(
            "dev",
            new Dictionary<string, InstalledComponent>(),
            new Dictionary<string, IReadOnlyList<AvailableComponent>>());

        Assert.Null(executor.FindRollbackTarget()); // истории нет — откатывать нечего

        var first = executor.TryStartApply(plan, catalog, backupFirst: false);
        Assert.NotNull(first);
        Assert.True(trust.Entered.Wait(TimeSpan.FromSeconds(10)));

        Assert.True(executor.IsBusy);
        Assert.Null(executor.TryStartApply(plan, catalog, backupFirst: false));
        Assert.Null(executor.TryStartRollback(new UpdateRunState { Id = "old", Status = "ok" }));
        await Assert.ThrowsAsync<UpdateBusyException>(() => executor.ApplyAsync(plan, catalog, false, CancellationToken.None));

        trust.Release.Set();
        var run = await first!;

        // Отклонён на preflight: снимок ещё не снят, восстанавливать нечего, шаг помечен ошибкой.
        Assert.Equal("error", run.Status);
        Assert.Null(run.Snapshot);
        Assert.DoesNotContain(run.Steps, s => s.Status == "running");
        Assert.Contains(run.Steps, s => s.Name == "preflight" && s.Status == "error");
        Assert.False(executor.IsBusy);
    }

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    private sealed class BlockingTrust : IReleaseTrustPolicy
    {
        public ManualResetEventSlim Entered { get; } = new();
        public ManualResetEventSlim Release { get; } = new();

        public TrustVerdict Verify(IReadOnlyCollection<AvailableComponent> candidates)
        {
            Entered.Set();
            Release.Wait(TimeSpan.FromSeconds(30));
            return TrustVerdict.Reject("тестовый отказ");
        }
    }

    private sealed class PlainHttpFactory : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new();
    }
}
