// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

import type { FirmwareTarget } from '../../api/firmware';

type T = (key: string, options?: Record<string, unknown>) => string;

/** Installed version, with the framework under it when the board declares a project of its own, and a newer offered one. */
export function firmwareVersionLabel(target: FirmwareTarget): string | null {
  const installed = target.installedVersion?.trim();
  if (!installed) return null;
  const framework = target.frameworkVersion?.trim();
  const name = target.adapterSource === 'EspHome' ? 'ESPHome ' : '';
  const base = framework ? `${installed} (${name}${framework})` : installed;
  // A newer version the board itself offers (an HA update entity).
  const available = target.availableVersion?.trim();
  return available ? `${base} → ${available}` : base;
}

/** Chip family and board, whichever the board reported. */
export function firmwareHardwareLabel(target: FirmwareTarget): string | null {
  const parts = [target.chipFamily, target.board].map((p) => p?.trim()).filter(Boolean);
  return parts.length ? parts.join(' · ') : null;
}

/** How the board gets updated; a sleeping board only when it wakes. Keys live in the caller's namespace. */
export function firmwareMethodLabel(target: FirmwareTarget, t: T): string {
  const method = t(`firmware.method.${target.updateMethod}`, { defaultValue: target.updateMethod });
  return target.sleepy ? `${method}, ${t('firmware.sleepy')}` : method;
}
