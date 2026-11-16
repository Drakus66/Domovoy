// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

import { useCallback, useEffect, useState } from 'react';
import { useTranslation } from 'react-i18next';
import { Box, Button, CircularProgress, Stack, Typography } from '@mui/material';
import OpenInNewRoundedIcon from '@mui/icons-material/OpenInNewRounded';
import RefreshRoundedIcon from '@mui/icons-material/RefreshRounded';
import { builderUrl, probeBuilder } from './esphomeBuilder';

type State = 'checking' | 'available' | 'unavailable' | 'remote';

/**
 * ESPHome section of the settings page (ESP32 programme, step 0): the builder runs beside the house as
 * shipped upstream, and this card only says whether it is up and opens it. Its login is its own.
 */
export default function EsphomeBuilderCard() {
  const { t } = useTranslation('settings');
  const url = builderUrl();
  const [state, setState] = useState<State>(url ? 'checking' : 'remote');

  const check = useCallback(() => {
    if (!url) return;
    setState('checking');
    void probeBuilder(url).then((ok) => setState(ok ? 'available' : 'unavailable'));
  }, [url]);

  useEffect(() => { check(); }, [check]);

  if (state === 'remote') {
    return <Typography variant="body2" color="text.secondary">{t('esphome.remote')}</Typography>;
  }

  if (state === 'checking') {
    return (
      <Stack direction="row" spacing={1} alignItems="center">
        <CircularProgress size={16} />
        <Typography variant="body2" color="text.secondary">{t('esphome.checking')}</Typography>
      </Stack>
    );
  }

  if (state === 'available') {
    return (
      <Box>
        <Typography variant="body2">{t('esphome.available')}</Typography>
        <Button
          component="a"
          href={url!}
          target="_blank"
          rel="noopener noreferrer"
          variant="contained"
          size="small"
          startIcon={<OpenInNewRoundedIcon />}
          sx={{ mt: 1.5 }}
        >
          {t('esphome.open')}
        </Button>
        <Typography variant="caption" color="text.secondary" display="block" mt={1.5}>
          {t('esphome.loginHint')}
        </Typography>
      </Box>
    );
  }

  return (
    <Box>
      <Typography variant="body2">{t('esphome.unavailable', { url })}</Typography>
      <Typography variant="caption" color="text.secondary" display="block" mt={1}>
        {t('esphome.enableHint')}
      </Typography>
      <Button size="small" startIcon={<RefreshRoundedIcon />} onClick={check} sx={{ mt: 1 }}>
        {t('esphome.recheck')}
      </Button>
    </Box>
  );
}
