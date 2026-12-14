// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

import { useEffect, useState } from 'react';
import { useTranslation } from 'react-i18next';
import { firmwareApi, type FirmwareTarget } from '../../api/firmware';
import { espHomeApi, macOfFirmwareTarget, type EspHomeApiBoard } from '../../api/espHomeApi';
import { PERMISSIONS, useCan } from '../../store/permissions';
import TechRow from './TechRow';
import { firmwareHardwareLabel, firmwareMethodLabel, firmwareVersionLabel } from './firmwareLabels';

/**
 * Firmware lines of the device card (Epic 4O, phase 1): the board behind the device — its version, chip,
 * address and how it gets updated. The board may front other devices too (a Native hub). Renders nothing
 * when no adapter reported a board for this device, or while the request is in flight.
 *
 * For an ESPHome board the owner also sees the channel (ESP32 step 3): the native API while it is connected,
 * MQTT otherwise. The board records are the owner's (system.admin), so the line is not shown to others.
 */
export default function DeviceFirmwareRows({ deviceId }: { deviceId: string }) {
  const { t } = useTranslation('devices');
  const canSeeBoards = useCan(PERMISSIONS.systemAdmin);
  const [target, setTarget] = useState<FirmwareTarget | null>(null);
  // undefined — not an ESPHome board or not the owner's to see: no line; null — no API record: MQTT.
  const [apiBoard, setApiBoard] = useState<EspHomeApiBoard | null | undefined>(undefined);

  useEffect(() => {
    let cancelled = false;
    setTarget(null);
    firmwareApi.forDevice(deviceId)
      .then((tg) => { if (!cancelled) setTarget(tg); })
      .catch(() => { if (!cancelled) setTarget(null); });
    return () => { cancelled = true; };
  }, [deviceId]);

  const mac = target ? macOfFirmwareTarget(target.targetId) : null;
  useEffect(() => {
    setApiBoard(undefined);
    if (!mac || !canSeeBoards) return undefined;
    let cancelled = false;
    espHomeApi.get(mac)
      .then((b) => { if (!cancelled) setApiBoard(b); })
      .catch(() => { if (!cancelled) setApiBoard(undefined); });
    return () => { cancelled = true; };
  }, [mac, canSeeBoards]);

  if (!target) return null;

  const version = firmwareVersionLabel(target);
  const hardware = firmwareHardwareLabel(target);
  const others = target.deviceIds.filter((id) => id !== deviceId).length;
  const channel = apiBoard === undefined ? null
    : apiBoard?.adopted && apiBoard.state === 'connected' ? t('firmware.channelApi')
      : apiBoard?.adopted ? t('firmware.channelApiDown')
        : t('firmware.channelMqtt');

  return (
    <>
      <TechRow label={t('firmware.version')} value={version ?? t('firmware.unknown')} />
      {hardware && <TechRow label={t('firmware.hardware')} value={hardware} />}
      {target.address && <TechRow label={t('firmware.address')} value={target.address} mono />}
      {channel && <TechRow label={t('firmware.channel')} value={channel} />}
      <TechRow label={t('firmware.update')} value={firmwareMethodLabel(target, t)} />
      {others > 0 && (
        <TechRow label={t('firmware.board')} value={t('firmware.shared', { name: target.name, count: others })} />
      )}
    </>
  );
}
