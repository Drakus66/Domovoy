// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

using Docker.DotNet;
using Docker.DotNet.Models;

namespace Domovoy.Updater.Services;

/// <summary>What one look at a container says about whether it came up.</summary>
public enum ReadinessVerdict
{
    /// <summary>Not up yet — keep waiting until the timeout.</summary>
    Pending,

    /// <summary>Running, and healthy if it declares a healthcheck.</summary>
    Ready,

    /// <summary>Will not come up by waiting: unhealthy or dead.</summary>
    Failed,
}

/// <summary>
/// Waits until recreated containers actually run (roadmap Epic 3K).
///
/// <para><b>Why.</b> <c>docker compose up -d</c> returns as soon as the container is <i>started</i>. A
/// service that crashes on its first second — a missing env key, a broken migration — leaves compose
/// with exit code 0, and the run used to report success over a house with a dead db-gateway. So every
/// recreated group is watched until it runs (and passes its healthcheck, when it has one) within
/// <c>ContainerStartTimeoutSeconds</c>; otherwise the step fails and the run restores its snapshot.</para>
///
/// <para>A container without a healthcheck counts as up only when two consecutive looks see the same
/// start: one look at a crash-looping container can land in the second it happens to be running.</para>
/// </summary>
public static class ContainerReadiness
{
    public static readonly TimeSpan DefaultPollInterval = TimeSpan.FromSeconds(2);

    /// <summary>Verdict for a single observation, with a human-readable reason for the journal.</summary>
    public static (ReadinessVerdict Verdict, string Detail) Evaluate(ContainerState? state)
    {
        if (state is null) return (ReadinessVerdict.Pending, "контейнер не найден");

        if (state.Dead) return (ReadinessVerdict.Failed, $"контейнер в состоянии dead (код {state.ExitCode})");

        if (state.Restarting || !state.Running)
        {
            var reason = string.IsNullOrWhiteSpace(state.Error) ? "" : $": {state.Error}";
            return (ReadinessVerdict.Pending, $"состояние {state.Status} (код {state.ExitCode}){reason}");
        }

        return state.Health?.Status switch
        {
            null or "" or "none" or "healthy" => (ReadinessVerdict.Ready, "работает"),
            "unhealthy" => (ReadinessVerdict.Failed, $"healthcheck не проходит ({state.Health.FailingStreak} раз подряд)"),
            var other => (ReadinessVerdict.Pending, $"healthcheck: {other}"),
        };
    }

    /// <summary>Inspects containers through Docker; a missing container reads as <c>null</c>.</summary>
    public static Func<string, CancellationToken, Task<ContainerState?>> ProbeOf(IDockerClient docker) =>
        async (container, ct) =>
        {
            try
            {
                return (await docker.Containers.InspectContainerAsync(container, ct)).State;
            }
            catch (DockerContainerNotFoundException)
            {
                return null;
            }
        };

    /// <summary>
    /// Returns once every container is ready; throws <see cref="ComposeException"/> when one fails or the
    /// timeout runs out — the same exception a failed <c>compose up</c> throws, so callers handle both alike.
    /// </summary>
    public static async Task WaitAsync(
        Func<string, CancellationToken, Task<ContainerState?>> probe,
        IReadOnlyCollection<string> containers,
        TimeSpan timeout,
        TimeSpan pollInterval,
        CancellationToken ct)
    {
        var deadline = DateTimeOffset.UtcNow + timeout;
        var pending = containers.Distinct(StringComparer.Ordinal).ToList();
        var details = pending.ToDictionary(c => c, _ => "ещё не проверялся", StringComparer.Ordinal);

        // Последний увиденный старт контейнера без healthcheck: готов, только если он не сменился между двумя взглядами.
        var seenStart = new Dictionary<string, string>(StringComparer.Ordinal);

        while (true)
        {
            foreach (var container in pending.ToList())
            {
                var state = await probe(container, ct);
                var (verdict, detail) = Evaluate(state);
                details[container] = detail;

                switch (verdict)
                {
                    case ReadinessVerdict.Failed:
                        throw new ComposeException(
                            $"Контейнер '{container}' не поднялся.", $"{container}: {detail}");

                    case ReadinessVerdict.Ready when HasHealthcheck(state!):
                        pending.Remove(container);
                        break;

                    case ReadinessVerdict.Ready:
                        var started = state!.StartedAt ?? "";
                        if (seenStart.TryGetValue(container, out var before) && before == started)
                            pending.Remove(container);
                        else
                            seenStart[container] = started;
                        break;

                    default:
                        seenStart.Remove(container);
                        break;
                }
            }

            if (pending.Count == 0) return;

            if (DateTimeOffset.UtcNow >= deadline)
                throw new ComposeException(
                    $"Контейнеры не поднялись за {timeout.TotalSeconds:0} с.",
                    string.Join(Environment.NewLine, pending.Select(c => $"{c}: {details[c]}")));

            await Task.Delay(pollInterval, ct);
        }
    }

    private static bool HasHealthcheck(ContainerState state) =>
        state.Health?.Status is { Length: > 0 } status && status != "none";
}
