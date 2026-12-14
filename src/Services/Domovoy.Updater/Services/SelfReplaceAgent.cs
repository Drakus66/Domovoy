// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

using Docker.DotNet;
using Docker.DotNet.Models;

using Domovoy.Updater.Configuration;

using Microsoft.Extensions.Logging;

namespace Domovoy.Updater.Services;

/// <summary>
/// The one-shot mode that replaces the running updater (roadmap Epic 3K).
///
/// <para><b>Why a separate process at all.</b> A container cannot recreate itself: the instant it is
/// stopped, the code doing the recreating stops with it, leaving the system without an updater. So
/// the final step of an update starts a throwaway container from the <i>new</i> image, which
/// waits for the old one to exit and brings the service back through compose. Then it removes itself
/// (<c>AutoRemove</c>). This is the same shape watchtower uses, for the same reason.</para>
///
/// <para><b>It must not leave the house without an updater.</b> Once the old container is stopped, nobody
/// else is left to notice a failure: if the new image does not come up, the agent puts the previous image
/// back into the pin overlay and brings that up instead. Its output goes to <c>state/self-replace.log</c>
/// on the host — the container removes itself, and its stdout with it — and the outcome is written into
/// the run it finishes, so the UI does not keep showing "ok" over a failed replacement.</para>
///
/// <para>Runs before the web host is even built — see <c>Program.cs</c> — so this mode needs nothing
/// from the application: no bus, no database, no HTTP.</para>
/// </summary>
public static class SelfReplaceAgent
{
    /// <summary>Command-line switch that selects this mode; the container name follows it.</summary>
    public const string Switch = "--self-replace";

    /// <summary>Id of the run whose last step this is — the outcome is recorded there.</summary>
    public const string RunSwitch = "--run";

    /// <summary>Image to return to when the new one does not come up.</summary>
    public const string PreviousImageSwitch = "--previous-image";

    /// <summary>The agent's log, inside the installation's state directory.</summary>
    public const string LogFileName = "self-replace.log";

    private const string Step = "self-update";

    private static readonly TimeSpan StopTimeout = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(2);

    /// <summary>What the agent was asked to do.</summary>
    public sealed record Request(string Container, string? RunId, string? PreviousImage);

    /// <summary>Command line for an agent — the inverse of <see cref="Parse"/>.</summary>
    public static List<string> Arguments(string container, string? runId, string? previousImage)
    {
        var args = new List<string> { Switch, container };
        if (runId is { Length: > 0 }) args.AddRange(new[] { RunSwitch, runId });
        if (previousImage is { Length: > 0 }) args.AddRange(new[] { PreviousImageSwitch, previousImage });
        return args;
    }

    /// <summary>
    /// Reads the agent's command line; null when it is not an agent invocation. An agent started by an older
    /// updater passes only the container — then there is nothing to record into and nothing to return to
    /// but <c>pinned.prev.yml</c>.
    /// </summary>
    public static Request? Parse(IReadOnlyList<string> args)
    {
        var container = ValueAfter(args, Switch);
        return container is null ? null : new Request(container, ValueAfter(args, RunSwitch), ValueAfter(args, PreviousImageSwitch));
    }

    public static async Task<int> RunAsync(Request request, UpdaterOptions options, CancellationToken ct)
    {
        using var log = new AgentLog(Path.Combine(options.StateDirectory, LogFileName));
        var runs = new UpdateRunStore(options, log);
        var container = request.Container;

        log.Write($"Замена '{container}' (прогон {request.RunId ?? "—"}, прежний образ {request.PreviousImage ?? "—"})");

        using var docker = UpdaterDocker.CreateClient(options);
        await StopAsync(docker, container, log, ct);

        var compose = new ComposeRunner(options, new AgentLogger<ComposeRunner>(log));
        var timeout = TimeSpan.FromSeconds(Math.Max(1, options.ContainerStartTimeoutSeconds));

        try
        {
            // Тот же compose, что и у обычного шага: пин уже переписан основным процессом до его смерти,
            // поэтому здесь достаточно поднять сервис — и убедиться, что он работает.
            log.Write("Пересоздание службы обновлений…");
            log.Write(await compose.UpAsync(new[] { container }, ct));
            await ContainerReadiness.WaitAsync(ContainerReadiness.ProbeOf(docker), new[] { container }, timeout, PollInterval, ct);

            log.Write("Готово.");
            Record(runs, request.RunId, r => UpdateRunStore.WithStep(r, Step, "ok"));
            return 0;
        }
        catch (Exception ex)
        {
            var failure = ex is ComposeException compose1 ? compose1.Output : ex.Message;
            log.Write($"Новая версия не поднялась: {failure}");

            try
            {
                await ReturnToPreviousAsync(compose, request, log, ct);
                await ContainerReadiness.WaitAsync(ContainerReadiness.ProbeOf(docker), new[] { container }, timeout, PollInterval, ct);

                log.Write("Служба обновлений возвращена к прежней версии.");
                Record(runs, request.RunId, r => UpdateRunStore.WithStep(r, Step, "error", failure) with
                {
                    Status = "error",
                    Error = $"Новая версия службы обновлений не поднялась — возвращена прежняя. {failure}",
                });
                return 1;
            }
            catch (Exception restoreEx)
            {
                var restoreFailure = restoreEx is ComposeException compose2 ? compose2.Output : restoreEx.Message;
                log.Write($"Вернуть прежнюю версию не удалось: {restoreFailure}");
                Record(runs, request.RunId, r => UpdateRunStore.WithStep(r, Step, "error", failure) with
                {
                    Status = "error",
                    Error = "Служба обновлений не запущена: новая версия не поднялась, прежнюю вернуть не удалось. " +
                            $"Журнал агента — state/{LogFileName}; поднять вручную: docker compose up -d {container}. " +
                            restoreFailure,
                });
                return 2;
            }
        }
    }

    private static async Task StopAsync(IDockerClient docker, string container, AgentLog log, CancellationToken ct)
    {
        log.Write($"Ожидание остановки '{container}'…");

        // Останавливаем предшественника сами: он уже отчитался об успехе и ждёт замены.
        try
        {
            await docker.Containers.StopContainerAsync(
                container, new ContainerStopParameters { WaitBeforeKillSeconds = 30 }, ct);
        }
        catch (DockerContainerNotFoundException)
        {
            log.Write("Предшественник уже отсутствует.");
        }

        var deadline = DateTimeOffset.UtcNow + StopTimeout;
        while (DateTimeOffset.UtcNow < deadline)
        {
            try
            {
                var inspect = await docker.Containers.InspectContainerAsync(container, ct);
                if (!inspect.State.Running) break;
            }
            catch (DockerContainerNotFoundException)
            {
                break;
            }

            await Task.Delay(PollInterval, ct);
        }
    }

    /// <summary>
    /// Puts the previous image back into the pin overlay and brings it up. An agent started by an older
    /// updater is not told the previous image; then it is the updater's pin before the last write — the
    /// updater rewrites pins exactly once more, for itself, right before it launches the agent.
    /// </summary>
    private static async Task ReturnToPreviousAsync(
        ComposeRunner compose, Request request, AgentLog log, CancellationToken ct)
    {
        var previous = request.PreviousImage is { Length: > 0 } given
            ? given
            : compose.ReadPreviousPins().GetValueOrDefault(request.Container)
              ?? throw new InvalidOperationException("Прежний образ службы обновлений неизвестен — возвращать не к чему.");

        var pins = new Dictionary<string, string>(compose.ReadPins()) { [request.Container] = previous };
        await compose.WritePinsAsync(pins, ct);

        log.Write($"Возврат к прежней версии ({previous})…");
        log.Write(await compose.UpAsync(new[] { request.Container }, ct));
    }

    private static void Record(UpdateRunStore runs, string? runId, Func<Model.UpdateRunState, Model.UpdateRunState> change)
    {
        if (runId is { Length: > 0 }) runs.Amend(runId, change);
    }

    private static string? ValueAfter(IReadOnlyList<string> args, string name)
    {
        for (var i = 0; i < args.Count - 1; i++)
            if (args[i] == name) return args[i + 1];
        return null;
    }

    /// <summary>
    /// The agent's log: stdout plus a file in the installation's state directory, rewritten on every run.
    /// The container removes itself when done, so stdout alone would take the only account of a failed
    /// replacement with it.
    /// </summary>
    private sealed class AgentLog : ILogger, IDisposable
    {
        private readonly StreamWriter? _file;

        public AgentLog(string path)
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                _file = new StreamWriter(path, append: false) { AutoFlush = true };
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[self-replace] Журнал в файл не пишется: {ex.Message}");
            }
        }

        public void Write(string message)
        {
            var line = $"{DateTimeOffset.UtcNow:O} [self-replace] {message}";
            Console.WriteLine(line);
            try
            {
                _file?.WriteLine(line);
            }
            catch (IOException)
            {
                // Диск — не повод бросить замену на полпути.
            }
        }

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Write(exception is null ? formatter(state, exception) : $"{formatter(state, exception)}: {exception.Message}");

        public void Dispose() => _file?.Dispose();
    }

    private sealed class AgentLogger<T>(AgentLog log) : ILogger<T>
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            log.Log(logLevel, eventId, state, exception, formatter);
    }
}
