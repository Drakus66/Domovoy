// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

namespace Domovoy.DbGateway.Config;

/// <summary>
/// Backup platform options (roadmap Epic 3A). Bound from the <c>Backup</c> config section. These are
/// deploy-time paths (volumes); the user-facing schedule/retention lives in the runtime-editable
/// <c>backup_settings</c> document, not here.
/// </summary>
public class BackupOptions
{
    public const string SectionName = "Backup";

    /// <summary>
    /// Where bundles are written. Relative paths resolve against the content root; in compose this is a
    /// host bind-mount (<c>./data/backups</c>) so bundles survive the container.
    /// </summary>
    public string Directory { get; set; } = "backups";

    /// <summary>
    /// The plugin settings directory (Epic 1C <c>{plugins-root}/.settings</c>) when mounted into this
    /// container. Empty/missing — plugin settings are simply not bundled.
    /// </summary>
    public string? PluginSettingsDirectory { get; set; }

    /// <summary>
    /// The ESPHome builder's config directory (<c>./data/esphome</c>, compose profile <c>esphome</c>) when
    /// mounted into this container: board YAML, <c>secrets.yaml</c> and the builder's git history. Bundled
    /// under <c>esphome/</c> and restored in place — without the keys in it the boards accept no OTA.
    /// Empty/missing — the section is simply not bundled.
    /// </summary>
    public string? EsphomeConfigDirectory { get; set; }

    /// <summary>
    /// Extra host directories to archive into the bundle (service configs, safety rules, …). Backup-only:
    /// a restore extracts them to a staging folder next to the bundles for manual placement, never over
    /// live files.
    /// </summary>
    public List<string> IncludeDirectories { get; set; } = new();

    /// <summary>
    /// Delivery service (Epic 3K), asked for the component versions a bundle is being taken on.
    /// Unreachable — the manifest simply carries no <c>runtime</c> block; a backup is never blocked
    /// on it, because losing the backup is strictly worse than losing the version record.
    /// </summary>
    public string UpdaterBaseUrl { get; set; } = "http://domovoy-updater:8080";
}
