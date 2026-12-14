// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

import apiClient from './client';

export type PluginStatus =
  | 'Discovered' | 'Blocked' | 'Disabled' | 'Starting' | 'Running' | 'Stopped' | 'Failed';

export interface ResourceRequirements {
  cpuCores: number;
  memoryMb: number;
  gpu: boolean;
  internet: boolean;
}

/** A plugin's manifest + live supervision state (matches PluginSupervisor DTO, Epic 1C). */
export interface Plugin {
  id: string;
  name: string;
  version: string;
  description?: string | null;
  kind: string;
  providedCapabilities: string[];
  resources: ResourceRequirements;
  autoStart: boolean;
  status: PluginStatus;
  detail?: string | null;
  restartCount: number;
  lastStartedAt?: string | null;
  lastExitAt?: string | null;
  /** True when the plugin announced a settings schema — drives the settings button on the panel. */
  hasSettings: boolean;
  /** What the plugin may touch — its credentials are issued from this (plan «учётки плагинов»). Absent from an older supervisor. */
  access?: PluginAccessInfo;
  /** The OS user it runs as; null when the supervisor does not isolate plugins. */
  uid?: number | null;
}

/** The manifest's access block as the supervisor applies it (declared, or the device-adapter default). */
export interface PluginAccessInfo {
  /** False — the manifest declares nothing and the plugin runs with the device-adapter default. */
  declared: boolean;
  bus: { publish: string[]; subscribe: string[] };
  mqtt: { publish: string[]; subscribe: string[] };
  gateway: string[];
  deviceSources: string[];
}

/** One configurable plugin setting (mirrors PluginSettingDescriptor; the shape the dialog renders). */
export interface PluginSetting {
  key: string;
  kind: 'boolean' | 'number' | 'enum' | 'text' | 'secret' | string;
  label?: string | null;
  description?: string | null;
  default?: unknown;
  min?: number | null;
  max?: number | null;
  step?: number | null;
  unit?: string | null;
  values?: string[] | null;
  editor?: string | null;
  secret?: boolean;
}

/** Schema + current values for a plugin's settings (secrets are returned masked/blank). */
export interface PluginSettingsResponse {
  settings: PluginSetting[];
  values: Record<string, unknown>;
}

/** Serilog level names — what the supervisor assigns to captured plugin output. */
export type PluginLogLevel = 'Verbose' | 'Debug' | 'Information' | 'Warning' | 'Error' | 'Fatal';

/** One record of a plugin's output, captured by the supervisor from its stdout/stderr. */
export interface PluginLogRecord {
  seq: number;
  timestamp: string;
  level: PluginLogLevel | string;
  message: string;
  exception?: string | null;
  /** `stdout`, `stderr`, or `supervisor` for notes about the plugin (started, exited, lines dropped). */
  stream: string;
  category?: string | null;
}

export interface PluginLogsResponse {
  records: PluginLogRecord[];
  lastSeq: number;
  /** Which in-memory buffer the seqs belong to; changes when the supervisor restarts or the plugin is reinstalled. */
  epoch?: string;
}

/** Detected host resources the supervisor gates against. */
export interface HostResources {
  cpuCores: number;
  memoryMb: number;
  gpu: boolean;
  internet: boolean;
}

export interface PluginsResponse {
  host: HostResources;
  plugins: Plugin[];
}

/** Response of a plugin install: the outcome message and, on success, the freshly registered plugin. */
export interface InstallResponse {
  result: string;
  plugin?: Plugin | null;
}

export const pluginsApi = {
  getPlugins: (): Promise<PluginsResponse> =>
    apiClient.get<PluginsResponse>('/api/plugins').then((r) => r.data),

  start: (id: string): Promise<{ result: string }> =>
    apiClient.post(`/api/plugins/${encodeURIComponent(id)}/start`).then((r) => r.data),

  stop: (id: string): Promise<{ result: string }> =>
    apiClient.post(`/api/plugins/${encodeURIComponent(id)}/stop`).then((r) => r.data),

  /** Upload a plugin package (.zip with plugin.json + binaries); the supervisor extracts & auto-starts it. */
  install: (file: File): Promise<InstallResponse> => {
    const form = new FormData();
    form.append('package', file);
    return apiClient
      .post<InstallResponse>('/api/plugins/install', form, {
        headers: { 'Content-Type': 'multipart/form-data' },
        // Extract + start can outlast the default 30 s; a timeout here would just hide the outcome.
        timeout: 0,
      })
      .then((r) => r.data);
  },

  uninstall: (id: string): Promise<{ result: string }> =>
    apiClient.delete(`/api/plugins/${encodeURIComponent(id)}`).then((r) => r.data),

  /** Recent output of a plugin; `after` = last seq already shown, so polling returns only news. */
  getLogs: (id: string, after = 0): Promise<PluginLogsResponse> =>
    apiClient
      .get<PluginLogsResponse>(`/api/plugins/${encodeURIComponent(id)}/logs`, { params: { after } })
      .then((r) => r.data),

  /** Schema + current values of a plugin's settings (secrets masked). */
  getSettings: (id: string): Promise<PluginSettingsResponse> =>
    apiClient.get<PluginSettingsResponse>(`/api/plugins/${encodeURIComponent(id)}/settings`).then((r) => r.data),

  /** Save settings; the supervisor persists them and broadcasts them to the plugin (applied live). */
  updateSettings: (id: string, values: Record<string, unknown>): Promise<{ result: string }> =>
    apiClient.put(`/api/plugins/${encodeURIComponent(id)}/settings`, { values }).then((r) => r.data),
};
