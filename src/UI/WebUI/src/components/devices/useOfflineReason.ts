// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

import { useTranslation } from 'react-i18next';
import { ZIGBEE_ADAPTER_SOURCE, zigbeeOfflineReason } from '../../api/zigbee';
import { zigbeeAdapter } from '../../store/liveData';

/**
 * Почему устройство не в сети, если причина общая и известна: у Zigbee-устройств — вынутый стик или
 * неработающий Zigbee2MQTT (стик plug-and-play). Причина не хранится в устройстве — она одна на всю сеть
 * Zigbee и берётся из состояния координатора. `null` — устройство в сети или причина своя (не отвечает само).
 * Состояние координатора запрашивается только для Zigbee-устройств не в сети.
 */
export function useOfflineReason(device: { isOnline: boolean; adapterSource: string }): string | null {
  const { t } = useTranslation('devices');
  const relevant = !device.isOnline && device.adapterSource === ZIGBEE_ADAPTER_SOURCE;
  const adapter = zigbeeAdapter.use(relevant).data;
  const reason = relevant ? zigbeeOfflineReason(device, adapter) : null;
  return reason ? t(`status.offlineReason.${reason}`) : null;
}
