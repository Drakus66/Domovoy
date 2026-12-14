// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

import apiClient from './client';

export interface ZigbeeBridge {
  isOnline: boolean;
  version: string;
  coordinator: { type: string; address: string };
  network: { channel: number; panId: number };
  permitJoin: boolean;
  permitJoinTimeout: number;
  lastUpdated: string;
}

export interface ZigbeeDeviceState {
  state?: string;
  brightness?: number;
  color_temp?: number;
  temperature?: number;
  humidity?: number;
  illuminance?: number;
  contact?: boolean;
  occupancy?: boolean;
  battery?: number;
  linkquality?: number;
  [key: string]: unknown;
}

export interface ZigbeeDevice {
  ieeeAddress: string;
  friendlyName: string;
  type: string;
  supported: boolean;
  model: string;
  vendor: string;
  description: string;
  state: ZigbeeDeviceState;
  lastSeen: string;
}

export interface PermitJoinResponse {
  duration: number;
  message: string;
}

export const zigbeeApi = {
  getBridge: (): Promise<ZigbeeBridge> =>
    apiClient.get<ZigbeeBridge>('/api/zigbee/bridge').then((r) => r.data),

  getDevices: (): Promise<ZigbeeDevice[]> =>
    apiClient.get<ZigbeeDevice[]>('/api/zigbee/devices').then((r) => r.data),

  permitJoin: (duration: number): Promise<PermitJoinResponse> =>
    apiClient.post<PermitJoinResponse>('/api/zigbee/permit-join', { duration }).then((r) => r.data),

  renameDevice: (friendlyName: string, newName: string): Promise<unknown> =>
    apiClient
      .post(`/api/zigbee/devices/${encodeURIComponent(friendlyName)}/rename`, { newName })
      .then((r) => r.data),

  removeDevice: (friendlyName: string): Promise<unknown> =>
    apiClient
      .delete(`/api/zigbee/devices/${encodeURIComponent(friendlyName)}`)
      .then((r) => r.data),
};

/** Источник адаптера Zigbee2MQTT в реестре capability-устройств (`DeviceIdentity.AdapterSource`). */
export const ZIGBEE_ADAPTER_SOURCE = 'Zigbee2Mqtt';

/**
 * Capability-устройство, соответствующее устройству Zigbee. Адаптер публикует устройство под именем
 * `friendly_name` (а id выводит из IEEE-адреса хешем на сервере), поэтому сопоставление — по источнику
 * и имени; IEEE-адрес — запасной вариант для устройств, которые ещё не переименованы.
 */
export function findCapabilityDeviceId(
  devices: ReadonlyArray<{ id: string; name: string; adapterSource: string }>,
  zigbee: Pick<ZigbeeDevice, 'friendlyName' | 'ieeeAddress'>,
): string | null {
  const own = devices.filter((d) => d.adapterSource === ZIGBEE_ADAPTER_SOURCE);
  return own.find((d) => d.name === zigbee.friendlyName)?.id
    ?? own.find((d) => d.name === zigbee.ieeeAddress)?.id
    ?? null;
}

/**
 * Перевод правки состояния в терминах zigbee2mqtt (`state: 'ON'`, яркость 0..254) в команду общего
 * контура устройств (`on_off`, `brightness` в процентах) — так же, как её кодирует адаптер.
 */
export function toCapabilityCommand(updates: Record<string, unknown>): Record<string, unknown> {
  const set: Record<string, unknown> = {};
  if (typeof updates.state === 'string') set.on_off = updates.state.toUpperCase() === 'ON';
  if (typeof updates.brightness === 'number') {
    set.brightness = Math.round((Math.min(254, Math.max(0, updates.brightness)) / 254) * 100);
  }
  return set;
}

/** Что шлюз присылает в `ZigbeeBridgeInfoUpdated` (плоский объект, см. ZigbeeBridgeStateCache). */
export interface ZigbeeBridgeInfoEvent {
  version?: string;
  coordinatorType?: string;
  channel?: number;
  panId?: number;
  permitJoin?: boolean;
  permitJoinTimeout?: number;
}

/** Влить плоское событие о мосте во вложенную модель страницы. */
export function applyBridgeInfo(prev: ZigbeeBridge | null, info: ZigbeeBridgeInfoEvent): ZigbeeBridge | null {
  if (!prev) return prev;
  return {
    ...prev,
    version: info.version ?? prev.version,
    coordinator: { ...prev.coordinator, type: info.coordinatorType ?? prev.coordinator.type },
    network: {
      channel: info.channel ?? prev.network.channel,
      panId: info.panId ?? prev.network.panId,
    },
    permitJoin: info.permitJoin ?? prev.permitJoin,
    permitJoinTimeout: info.permitJoinTimeout ?? prev.permitJoinTimeout,
  };
}

/** Что шлюз присылает в `ZigbeeNetworkEvent`. */
export interface ZigbeeNetworkEventPayload {
  eventType: string;
  friendlyName: string;
  ieeeAddress?: string;
}

// ── Координатор (стик plug-and-play, rest-api 10) ─────────────────────────────────────────────

/**
 * Состояние координатора по запускателю в контейнере zigbee2mqtt: `absent` — стика нет (`selected` может
 * помнить вынутый), `candidate` — воткнуто, но нужен выбор владельца, `starting`/`running`/`failed` — Zigbee2MQTT,
 * `unavailable` — шлюз не дозвался запускателя (топология до 13 или старый шлюз).
 */
export type ZigbeeAdapterStateName = 'absent' | 'candidate' | 'starting' | 'running' | 'failed' | 'unavailable';

/** Почему ждёт выбора: подтвердить общий чип, выбрать из нескольких, вставлен другой адаптер, нужен тип. */
export type ZigbeeAdapterReason = 'confirm' | 'several' | 'other-adapter' | 'needs-adapter';

export interface ZigbeeAdapterCandidate {
  ident: string;
  device: string;
  label: string;
  manufacturer: string | null;
  product: string | null;
  vendorId: string | null;
  productId: string | null;
  /** `known` — опознан по отпечатку, `generic` — общий USB-UART чип, `unknown` — прочее. */
  match: 'known' | 'generic' | 'unknown';
  adapter: string | null;
}

export interface ZigbeeAdapterSelection {
  kind: 'usb' | 'tcp';
  label: string | null;
  adapter: string | null;
  ident: string | null;
  address: string | null;
  source: 'auto' | 'user' | 'env' | null;
  present: boolean;
}

export interface ZigbeeAdapterState {
  state: ZigbeeAdapterStateName;
  reason: ZigbeeAdapterReason | null;
  since: string | null;
  selected: ZigbeeAdapterSelection | null;
  port: string | null;
  candidates: ZigbeeAdapterCandidate[];
  error: string | null;
  retryAt: string | null;
  configAdapter: string | null;
  launcherVersion: string | null;
  zigbee2mqttVersion: string | null;
}

/** Типы адаптеров Zigbee2MQTT 2.x (`serial.adapter`). */
export const ZIGBEE_ADAPTER_TYPES = ['ember', 'zstack', 'deconz', 'zigate', 'zboss'] as const;
export type ZigbeeAdapterType = (typeof ZIGBEE_ADAPTER_TYPES)[number];

export type SelectAdapterRequest =
  | { kind: 'usb'; ident: string; adapter?: ZigbeeAdapterType }
  | { kind: 'tcp'; host: string; port: number; adapter: ZigbeeAdapterType };

/** Порт сетевого координатора по умолчанию (SLZB-06, TubesZB и другие на ser2net/zigstar). */
export const DEFAULT_TCP_PORT = 6638;

export const UNAVAILABLE_ADAPTER: ZigbeeAdapterState = {
  state: 'unavailable', reason: null, since: null, selected: null, port: null, candidates: [], error: null,
  retryAt: null, configAdapter: null, launcherVersion: null, zigbee2mqttVersion: null,
};

export const zigbeeAdapterApi = {
  /** Старый шлюз (rest-api до 10) не знает эндпоинта — это тоже «недоступно», а не ошибка страницы. */
  get: (): Promise<ZigbeeAdapterState> =>
    apiClient.get<ZigbeeAdapterState>('/api/zigbee/adapter')
      .then((r) => ({ ...UNAVAILABLE_ADAPTER, ...r.data }))
      .catch((err) => {
        if (err?.response?.status === 404) return UNAVAILABLE_ADAPTER;
        throw err;
      }),

  select: (req: SelectAdapterRequest): Promise<ZigbeeAdapterState> =>
    apiClient.post<ZigbeeAdapterState>('/api/zigbee/adapter/select', req).then((r) => r.data),

  forget: (): Promise<ZigbeeAdapterState> =>
    apiClient.post<ZigbeeAdapterState>('/api/zigbee/adapter/forget').then((r) => r.data),

  restart: (): Promise<ZigbeeAdapterState> =>
    apiClient.post<ZigbeeAdapterState>('/api/zigbee/adapter/restart').then((r) => r.data),
};

/**
 * Показывать ли «Zigbee» в меню: координатор выбран (пусть и вынут), воткнут кандидат или Z2M работает. Без
 * запускателя (`unavailable`) — как раньше, всегда; пока состояние не загружено — нет, чтобы пункт не мигал у
 * дома без Zigbee.
 */
export function isZigbeeInUse(adapter: ZigbeeAdapterState | undefined): boolean {
  if (!adapter) return false;
  if (adapter.state === 'unavailable') return true;
  return adapter.state !== 'absent' || adapter.selected !== null;
}

/** Почему Zigbee-устройство не в сети, если причина общая — в координаторе, а не в самом устройстве. */
export type ZigbeeOfflineReason = 'stickUnplugged' | 'bridgeFailed' | 'bridgeStarting';

export function zigbeeOfflineReason(
  device: { isOnline: boolean; adapterSource: string },
  adapter: ZigbeeAdapterState | undefined,
): ZigbeeOfflineReason | null {
  if (device.isOnline || device.adapterSource !== ZIGBEE_ADAPTER_SOURCE || !adapter) return null;
  switch (adapter.state) {
    case 'absent':
    case 'candidate':
      return 'stickUnplugged';
    case 'failed':
      return 'bridgeFailed';
    case 'starting':
      return 'bridgeStarting';
    default:
      return null;
  }
}
