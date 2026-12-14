// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

using Docker.DotNet;

using Domovoy.Updater.Configuration;

namespace Domovoy.Updater.Services;

/// <summary>
/// The one place a Docker client is built. The web host registers a single shared client from here;
/// the one-shot modes (install, self-replace), which run before the host exists, call it directly.
/// </summary>
public static class UpdaterDocker
{
    public static DockerClient CreateClient(UpdaterOptions options) =>
        new DockerClientConfiguration(new Uri(options.DockerSocket)).CreateClient();
}
