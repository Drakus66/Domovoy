// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

import apiClient from './client';

/** Where a board stands (matches Contracts `EspHomeApiBoardStates`). */
export type EspHomeApiBoardState =
  | 'found' | 'connecting' | 'connected' | 'needs_key' | 'key_rejected' | 'provisioning_closed'
  | 'unreachable' | 'not_supported' | 'api_version_mismatch' | 'wrong_board';

/** Encryption of the board's API (matches Contracts `EspHomeApiEncryption`). */
export type EspHomeApiEncryption = 'key_set' | 'zero_psk' | 'none' | 'unknown';

/**
 * An ESPHome board reached over its native API (ESP32 step 3, rest-api 12; matches DbGateway
 * `EspHomeApiBoardView`). Never carries the key itself — only whether there is one.
 */
export interface EspHomeApiBoard {
  /** Lowercase hex without separators, as the board reports it. */
  mac: string;
  name?: string | null;
  friendlyName?: string | null;
  /** Found address (mDNS, MQTT discovery, a probe or the board's dial-back). */
  address?: string | null;
  port?: number | null;
  /** Set by the owner; wins over the found address. */
  manualAddress?: string | null;
  manualPort?: number | null;
  foundBy: string[];
  encryption: EspHomeApiEncryption | string;
  adopted: boolean;
  hasKey: boolean;
  keySource?: 'provisioned' | 'entered' | string | null;
  hasPendingKey: boolean;
  state: EspHomeApiBoardState | string;
  lastError?: string | null;
  apiVersion?: string | null;
  outgoingSupported?: boolean | null;
  esphomeVersion?: string | null;
  firstSeenUtc: string;
  lastSeenUtc?: string | null;
  updatedUtc: string;
}

/** «Add by address» in flight: Connectivity tries it and learns the board from its hello. */
export interface EspHomeApiProbe {
  id: string;
  address: string;
  port: number;
  requestedUtc: string;
  lastError?: string | null;
  failedUtc?: string | null;
}

export interface EspHomeApiKey {
  mac: string;
  key?: string | null;
  keySource?: string | null;
  pendingKey?: string | null;
}

/** The port of ESPHome's native API unless the YAML says otherwise. */
export const ESPHOME_API_PORT = 6053;

const base = '/api/firmware/api-boards';
const mac = (m: string) => encodeURIComponent(m);

export const espHomeApi = {
  list: (): Promise<EspHomeApiBoard[]> => apiClient.get<EspHomeApiBoard[]>(base).then((r) => r.data),

  /** One board, or null when there is no record of it. */
  get: (m: string): Promise<EspHomeApiBoard | null> =>
    apiClient
      .get<EspHomeApiBoard>(`${base}/${mac(m)}`, { validateStatus: (s) => s === 200 || s === 404 })
      .then((r) => (r.status === 200 ? r.data : null)),

  connect: (m: string): Promise<void> => apiClient.post(`${base}/${mac(m)}/connect`).then(() => undefined),
  disconnect: (m: string): Promise<void> => apiClient.post(`${base}/${mac(m)}/disconnect`).then(() => undefined),

  /** The owner's address; an empty address clears it (back to the found one). */
  setAddress: (m: string, address: string | null, port: number | null): Promise<void> =>
    apiClient.put(`${base}/${mac(m)}/address`, { address, port }).then(() => undefined),

  /** The key from the board's YAML (`api: encryption: key:`); connects the board too. */
  setKey: (m: string, key: string): Promise<void> =>
    apiClient.put(`${base}/${mac(m)}/key`, { key }).then(() => undefined),

  revealKey: (m: string): Promise<EspHomeApiKey> =>
    apiClient.get<EspHomeApiKey>(`${base}/${mac(m)}/key`).then((r) => r.data),

  /** «Forget»: the record goes with its key. */
  forget: (m: string): Promise<void> => apiClient.delete(`${base}/${mac(m)}`).then(() => undefined),

  listProbes: (): Promise<EspHomeApiProbe[]> =>
    apiClient.get<EspHomeApiProbe[]>(`${base}/probes`).then((r) => r.data),

  addProbe: (address: string, port: number | null): Promise<EspHomeApiProbe> =>
    apiClient.post<EspHomeApiProbe>(`${base}/probes`, { address, port }).then((r) => r.data),

  deleteProbe: (id: string): Promise<void> =>
    apiClient.delete(`${base}/probes/${encodeURIComponent(id)}`).then(() => undefined),
};

/** `aabbccddeeff` → `aa:bb:cc:dd:ee:ff`, as it is printed on boards and routers. */
export function formatMac(m: string): string {
  return m.length === 12 ? m.match(/../g)!.join(':') : m;
}

/** Where Connectivity connects: the owner's address first, then the found one. */
export function boardEndpoint(b: EspHomeApiBoard): string | null {
  const host = b.manualAddress ?? b.address;
  if (!host) return null;
  const port = (b.manualAddress ? b.manualPort : b.port) ?? ESPHOME_API_PORT;
  return port === ESPHOME_API_PORT ? host : `${host}:${port}`;
}

/** The MAC behind an ESPHome firmware target (`esphome:<mac>`), or null for any other board. */
export function macOfFirmwareTarget(targetId: string): string | null {
  return targetId.startsWith('esphome:') ? targetId.slice('esphome:'.length) : null;
}
