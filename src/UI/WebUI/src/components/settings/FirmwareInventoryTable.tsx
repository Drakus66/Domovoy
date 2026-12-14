// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

import { useCallback, useEffect, useState } from 'react';
import { useTranslation } from 'react-i18next';
import {
  Alert, Box, Button, CircularProgress, Stack, Table, TableBody, TableCell, TableHead, TableRow, Typography,
} from '@mui/material';
import RefreshRoundedIcon from '@mui/icons-material/RefreshRounded';
import { firmwareApi, type FirmwareTarget } from '../../api/firmware';
import {
  firmwareHardwareLabel, firmwareMethodLabel, firmwareVersionLabel,
} from '../devices/firmwareLabels';
import { fmtDateTime } from '../../i18n/format';

/**
 * Firmware inventory (Epic 4O, phase 1, read-only): every board an adapter reported — ESPHome boards, Native
 * hubs, Zigbee devices — with its version, address and how it gets updated. Works without the ESPHome builder:
 * the boards report themselves over MQTT.
 */
export default function FirmwareInventoryTable() {
  const { t } = useTranslation('settings');
  const [targets, setTargets] = useState<FirmwareTarget[] | null>(null);
  const [error, setError] = useState(false);

  const load = useCallback(() => {
    setError(false);
    firmwareApi.listTargets()
      .then(setTargets)
      .catch(() => { setTargets(null); setError(true); });
  }, []);

  useEffect(() => { load(); }, [load]);

  if (error) {
    return (
      <Alert severity="error" action={<Button size="small" onClick={load}>{t('firmware.retry')}</Button>}>
        {t('firmware.loadError')}
      </Alert>
    );
  }

  if (targets === null) return <CircularProgress size={20} />;

  if (targets.length === 0) {
    return <Typography variant="body2" color="text.secondary">{t('firmware.empty')}</Typography>;
  }

  return (
    <Box>
      <Box sx={{ overflowX: 'auto' }}>
        <Table size="small">
          <TableHead>
            <TableRow>
              <TableCell>{t('firmware.table.board')}</TableCell>
              <TableCell>{t('firmware.table.version')}</TableCell>
              <TableCell>{t('firmware.table.hardware')}</TableCell>
              <TableCell>{t('firmware.table.address')}</TableCell>
              <TableCell>{t('firmware.table.update')}</TableCell>
              <TableCell align="right">{t('firmware.table.devices')}</TableCell>
            </TableRow>
          </TableHead>
          <TableBody>
            {targets.map((tg) => (
              <TableRow key={tg.targetId}>
                <TableCell>
                  <Typography variant="body2">{tg.name}</Typography>
                  <Typography variant="caption" color="text.secondary" title={fmtDateTime(tg.reportedAt)}>
                    {t(`firmware.source.${tg.adapterSource}`, { defaultValue: tg.adapterSource })}
                  </Typography>
                </TableCell>
                <TableCell>{firmwareVersionLabel(tg) ?? '—'}</TableCell>
                <TableCell>{firmwareHardwareLabel(tg) ?? '—'}</TableCell>
                <TableCell sx={{ fontFamily: 'monospace' }}>{tg.address ?? '—'}</TableCell>
                <TableCell>{firmwareMethodLabel(tg, t)}</TableCell>
                <TableCell align="right">{tg.deviceIds.length}</TableCell>
              </TableRow>
            ))}
          </TableBody>
        </Table>
      </Box>
      <Stack direction="row" justifyContent="flex-end" mt={1}>
        <Button size="small" startIcon={<RefreshRoundedIcon />} onClick={load}>{t('firmware.refresh')}</Button>
      </Stack>
    </Box>
  );
}
