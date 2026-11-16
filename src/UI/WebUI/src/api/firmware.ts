// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

import apiClient from './client';

/** How a board gets a new image (matches Contracts FirmwareUpdateMethods). */
export type FirmwareUpdateMethod = 'ota' | 'manual' | 'unknown' | string;

/**
 * A board and its firmware (Epic 4O, phase 1 — read-only inventory; matches DbGateway FirmwareTargetView).
 * One board may front several devices: a Native hub is one target for all its devices.
 */
export interface FirmwareTarget {
  /** `esphome:<mac>` | `native:<hub>` | `zigbee:<ieee>` | `mqtt:<device key>`. */
  targetId: string;
  adapterSource: string;
  name: string;
  deviceIds: string[];
  chipFamily?: string | null;
  board?: string | null;
  installedVersion?: string | null;
  /** The framework under a project version (ESPHome release), when the board declares a project. */
  frameworkVersion?: string | null;
  /** A newer version the board itself announces (HA update entity), when it differs. */
  availableVersion?: string | null;
  address?: string | null;
  updateMethod: FirmwareUpdateMethod;
  sleepy: boolean;
  firstSeenAt: string;
  reportedAt: string;
}

export const firmwareApi = {
  listTargets: (): Promise<FirmwareTarget[]> =>
    apiClient.get<FirmwareTarget[]>('/api/firmware/targets').then((r) => r.data),

  /** The board fronting a device, or null when no adapter reported one. */
  forDevice: (deviceId: string): Promise<FirmwareTarget | null> =>
    apiClient
      .get<FirmwareTarget>(`/api/firmware/targets/by-device/${encodeURIComponent(deviceId)}`, {
        validateStatus: (s) => s === 200 || s === 404,
      })
      .then((r) => (r.status === 200 ? r.data : null)),
};
