// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

import { useCallback, useEffect, useMemo, useState } from 'react';
import { useTranslation } from 'react-i18next';
import i18n from 'i18next';
import { HubConnection } from '@microsoft/signalr';
import {
  capabilityDevicesApi, CapabilityDevice, isUnassignedZone,
} from '../../api/capabilityDevices';
import { Zone } from '../../api/zones';
import type { ZigbeeAdapterState } from '../../api/zigbee';
import { buildDeviceHubConnection, startDeviceHub } from '../../api/deviceHub';
import {
  applyDeviceCommand, applyDeviceState, capabilityDevices, patchAliases, patchDevice, zigbeeAdapter,
  zones as zonesResource,
} from '../../store/liveData';
import type { CommandFn } from './CapabilityControls';
import { deviceLabel, proposeZoneName } from './deviceNaming';
import { useDeviceRename } from './useDeviceRename';
import { apiErrorMessage } from '../../api/errors';

/**
 * Одна коллекция устройств на всё приложение: список, зоны, живое состояние по SignalR и действия
 * над устройством (команда, зона, псевдоним, тип).
 *
 * Зачем. Главная страница и реестр устройств несли около 120 строк построчной копипасты — свой fetch,
 * свой `zoneName`, свои четыре обработчика, свой хаб — и, что важнее, каждая держала СВОЙ список.
 * Главная жила по SignalR, реестр — на 20-секундном поллинге, и один и тот же дом выглядел на двух
 * страницах по-разному. Теперь список общий (см. `store/liveData`), а хаб один на всех подписчиков.
 */

// Один хаб на приложение: подписчики считаются, последний уходящий останавливает соединение.
// Раньше каждая страница поднимала своё соединение и получала весь поток состояний независимо.
//
// Флаг отмены живёт в замыкании КОНКРЕТНОГО соединения, а не в модуле. С общим флагом переход между
// страницами ломался: уходящая страница гасила соединение, приходящая сразу заводила новое и
// сбрасывала флаг — и onclose старого соединения, сработавший позже, видел «не отменено» и
// перезапускал остановленное соединение. Получалось осиротевшее второе соединение с хабом.
interface HubLease {
  conn: HubConnection;
  cancel: () => void;
}

let hub: HubLease | null = null;
let hubUsers = 0;

/**
 * События хаба, которые общий обработчик сознательно пропускает: их слушает только страница Zigbee
 * (через дополнительные обработчики {@link acquireHub}). Без пустого обработчика SignalR пишет
 * предупреждение на каждое такое событие на любой другой странице.
 */
const IGNORED_HUB_EVENTS = ['ZigbeeBridgeStateChanged', 'ZigbeeBridgeInfoUpdated', 'ZigbeeNetworkEvent'];

function openHub(): HubLease {
  let cancelled = false;
  const isCancelled = () => cancelled;
  const conn = buildDeviceHubConnection();

  conn.on('DeviceStateUpdated', (deviceId: string, state: Record<string, unknown>) => {
    applyDeviceState(deviceId, state);
  });
  // Новое устройство в доме — перечитываем список: описания capability по хабу не приходят.
  conn.on('DeviceDiscovered', () => { capabilityDevices.refresh(); });
  // Координатор Zigbee: стик вставили или вынули — меню, карточка адаптера и пометки устройств.
  conn.on('ZigbeeAdapterStateChanged', (state: ZigbeeAdapterState) => { zigbeeAdapter.set(() => state); });
  // Без обработчика SignalR пишет предупреждение на каждое такое событие.
  IGNORED_HUB_EVENTS.forEach((name) => conn.on(name, () => undefined));
  conn.onclose(() => { if (!isCancelled()) startDeviceHub(conn, isCancelled); });

  startDeviceHub(conn, isCancelled);
  return {
    conn,
    cancel: () => {
      cancelled = true;
      void conn.stop();
    },
  };
}

/**
 * Подписаться на общий хаб устройств; `onEvent` — дополнительные обработчики экрана (снимаются при
 * отписке). Возвращает функцию отписки.
 */
export function acquireHub(onEvents?: Record<string, (...args: never[]) => void>): () => void {
  hubUsers += 1;
  if (hubUsers === 1) hub = openHub();
  const lease = hub!;
  const extra = Object.entries(onEvents ?? {}) as Array<[string, (...args: unknown[]) => void]>;
  extra.forEach(([name, handler]) => lease.conn.on(name, handler));

  let released = false;
  return () => {
    if (released) return;
    released = true;
    extra.forEach(([name, handler]) => lease.conn.off(name, handler));
    hubUsers -= 1;
    if (hubUsers === 0) {
      lease.cancel();
      if (hub === lease) hub = null;
    }
  };
}

export interface DeviceCollection {
  devices: CapabilityDevice[];
  zones: Zone[];
  loading: boolean;
  /** Последняя ошибка действия/загрузки; `null` очищает её. */
  error: string | null;
  setError: (value: string | null) => void;
  refresh: () => Promise<void>;
  /** Имя зоны устройства с локализованными запасными вариантами. */
  zoneName: (zoneId?: string | null) => string;
  handleCommand: CommandFn;
  handleAssignZone: (deviceId: string, zoneId: string | null) => void;
  handleSetAlias: (deviceId: string, alias: string | null) => void;
  handleSetArchetype: (deviceId: string, archetype: string | null) => void;
  /** Диалог переименования при смене зоны (Эпик 3G) — вставить в дерево страницы. */
  renameDialog: React.ReactNode;
}

export function useDeviceCollection(): DeviceCollection {
  const { t } = useTranslation('devices');
  const [error, setError] = useState<string | null>(null);

  const devicesState = capabilityDevices.use();
  const zonesState = zonesResource.use();
  const devices = useMemo(() => devicesState.data ?? [], [devicesState.data]);
  const zones = useMemo(() => zonesState.data ?? [], [zonesState.data]);

  useEffect(() => acquireHub(), []);

  useEffect(() => {
    // i18n.t, а не хук t: зависимость от t пересоздавала бы эффекты вокруг соединения при смене языка.
    if (devicesState.error) setError(i18n.t('devices:errors.loadDevices'));
  }, [devicesState.error]);

  const unassignedLabel = t('unassigned');
  const zoneName = useCallback(
    (zoneId?: string | null): string => {
      if (isUnassignedZone(zoneId)) return unassignedLabel;
      return zones.find((z) => z.id === zoneId)?.name ?? unassignedLabel;
    },
    [zones, unassignedLabel],
  );

  const handleCommand = useCallback<CommandFn>((deviceId, set) => {
    applyDeviceCommand(deviceId, set); // оптимистично: контрол отражает намерение сразу
    capabilityDevicesApi.sendCommand(deviceId, set)
      .catch((err) => {
        // Отказ (403 по политике доступа, 503 «нет данных доступа») или сбой: команда не ушла, а
        // плитка уже показывает новое состояние — перечитываем реестр, чтобы вернуть правду.
        setError(apiErrorMessage(err, i18n.t('devices:errors.command')));
        void capabilityDevices.refresh();
      });
  }, []);

  const { dialog: renameDialog, requestRename } = useDeviceRename(patchAliases);

  const handleAssignZone = useCallback((deviceId: string, zoneId: string | null) => {
    const device = devices.find((d) => d.id === deviceId);
    patchDevice(deviceId, { zoneId: zoneId ?? '' });
    capabilityDevicesApi.assignZone(deviceId, zoneId)
      .catch((err) => { setError(apiErrorMessage(err, i18n.t('devices:errors.assignZone'))); void capabilityDevices.refresh(); });

    if (device) {
      const newZoneName = zoneId ? (zones.find((z) => z.id === zoneId)?.name ?? null) : null;
      const current = deviceLabel(device);
      requestRename([{ device, current, proposed: proposeZoneName(current, newZoneName, zones.map((z) => z.name)) }]);
    }
  }, [devices, zones, requestRename]);

  const handleSetAlias = useCallback((deviceId: string, alias: string | null) => {
    patchDevice(deviceId, { alias });
    capabilityDevicesApi.setAlias(deviceId, alias)
      .catch((err) => { setError(apiErrorMessage(err, i18n.t('devices:errors.setAlias'))); void capabilityDevices.refresh(); });
  }, []);

  const handleSetArchetype = useCallback((deviceId: string, archetype: string | null) => {
    patchDevice(deviceId, { archetype });
    capabilityDevicesApi.setArchetype(deviceId, archetype)
      .catch((err) => { setError(apiErrorMessage(err, i18n.t('devices:errors.setArchetype'))); void capabilityDevices.refresh(); });
  }, []);

  return {
    devices,
    zones,
    loading: devicesState.loading,
    error,
    setError,
    refresh: capabilityDevices.refresh,
    zoneName,
    handleCommand,
    handleAssignZone,
    handleSetAlias,
    handleSetArchetype,
    renameDialog,
  };
}
