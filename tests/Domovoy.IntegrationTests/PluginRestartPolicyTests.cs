// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

using Supervisor = Domovoy.PluginSupervisor.Plugins.PluginSupervisor;

using Xunit;

namespace Domovoy.IntegrationTests;

/// <summary>
/// The crash-restart cap counts <i>consecutive</i> crashes (roadmap Epic 1C). A plugin that ran for a long time
/// before exiting broke the streak — otherwise one crash a week would add up to a permanent <c>Failed</c>.
/// </summary>
public class PluginRestartPolicyTests
{
    private static readonly DateTime Started = new(2026, 12, 1, 12, 0, 0, DateTimeKind.Utc);
    private static readonly TimeSpan Window = TimeSpan.FromMinutes(10);

    [Fact]
    public void ACrashAfterALongRun_StartsTheCountOver() =>
        Assert.Equal(0, Supervisor.RestartsBeforeExit(4, Started, Started.AddDays(7), Window));

    [Fact]
    public void ACrashRightAfterStart_KeepsCounting() =>
        Assert.Equal(4, Supervisor.RestartsBeforeExit(4, Started, Started.AddSeconds(30), Window));

    [Fact]
    public void TheWindowItselfCountsAsStable() =>
        Assert.Equal(0, Supervisor.RestartsBeforeExit(3, Started, Started + Window, Window));

    [Fact]
    public void NeverStarted_KeepsTheCount() =>
        Assert.Equal(2, Supervisor.RestartsBeforeExit(2, null, Started, Window));
}
