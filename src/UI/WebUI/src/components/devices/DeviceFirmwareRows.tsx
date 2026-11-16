// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

import { useEffect, useState } from 'react';
import { useTranslation } from 'react-i18next';
import { firmwareApi, type FirmwareTarget } from '../../api/firmware';
import TechRow from './TechRow';
import { firmwareHardwareLabel, firmwareMethodLabel, firmwareVersionLabel } from './firmwareLabels';

/**
 * Firmware lines of the device card (Epic 4O, phase 1): the board behind the device — its version, chip,
 * address and how it gets updated. The board may front other devices too (a Native hub). Renders nothing
 * when no adapter reported a board for this device, or while the request is in flight.
 */
export default function DeviceFirmwareRows({ deviceId }: { deviceId: string }) {
  const { t } = useTranslation('devices');
  const [target, setTarget] = useState<FirmwareTarget | null>(null);

  useEffect(() => {
    let cancelled = false;
    setTarget(null);
    firmwareApi.forDevice(deviceId)
      .then((tg) => { if (!cancelled) setTarget(tg); })
      .catch(() => { if (!cancelled) setTarget(null); });
    return () => { cancelled = true; };
  }, [deviceId]);

  if (!target) return null;

  const version = firmwareVersionLabel(target);
  const hardware = firmwareHardwareLabel(target);
  const others = target.deviceIds.filter((id) => id !== deviceId).length;

  return (
    <>
      <TechRow label={t('firmware.version')} value={version ?? t('firmware.unknown')} />
      {hardware && <TechRow label={t('firmware.hardware')} value={hardware} />}
      {target.address && <TechRow label={t('firmware.address')} value={target.address} mono />}
      <TechRow label={t('firmware.update')} value={firmwareMethodLabel(target, t)} />
      {others > 0 && (
        <TechRow label={t('firmware.board')} value={t('firmware.shared', { name: target.name, count: others })} />
      )}
    </>
  );
}
