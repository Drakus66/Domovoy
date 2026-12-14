// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

import { useCallback, useMemo } from 'react';
import { useTranslation } from 'react-i18next';
import type { CapabilityDevice } from '../../api/capabilityDevices';
import { capabilityDevices } from '../../store/liveData';
import { deviceLabel } from './deviceNaming';

export interface DeviceNames {
  /** Общий список устройств (живой по SignalR, один опрос на приложение). */
  devices: CapabilityDevice[];
  loading: boolean;
  error: unknown;
  /** Отображаемое имя устройства по id: псевдоним, имя по типу или имя адаптера — как везде. */
  nameOf: (deviceId: string | null | undefined, fallback?: string) => string;
  /** Устройства, отсортированные по отображаемому имени, — для выпадающих списков. */
  sorted: CapabilityDevice[];
}

/**
 * Имена устройств для экранов, которым нужен список «id → имя».
 *
 * Зачем. Страницы грузили устройства сами (мимо общего `capabilityDevices`) и показывали сырое
 * `d.name` — у Zigbee это IEEE-адрес вида `0xa4c1…`, хотя пользователь дал устройству имя. Здесь
 * один источник списка и одно правило имени ({@link deviceLabel}).
 *
 * @param enabled false — не подписываться (например, пока диалог закрыт).
 */
export function useDeviceNames(enabled = true): DeviceNames {
  // Подписка на язык: имя по типу («Датчик движения») локализовано.
  const { i18n } = useTranslation('devices');
  const { data, loading, error } = capabilityDevices.use(enabled);

  const devices = useMemo(() => data ?? [], [data]);

  const labels = useMemo(() => {
    void i18n.language;
    return new Map(devices.map((d) => [d.id, deviceLabel(d)]));
  }, [devices, i18n.language]);

  const nameOf = useCallback(
    (deviceId: string | null | undefined, fallback?: string) =>
      (deviceId ? labels.get(deviceId) : undefined) ?? fallback ?? deviceId ?? '',
    [labels],
  );

  const sorted = useMemo(
    () => [...devices].sort((a, b) => (labels.get(a.id) ?? '').localeCompare(labels.get(b.id) ?? '')),
    [devices, labels],
  );

  return { devices, loading, error, nameOf, sorted };
}
