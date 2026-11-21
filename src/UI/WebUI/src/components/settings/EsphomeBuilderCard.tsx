// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

import { useCallback, useEffect, useState } from 'react';
import { useTranslation } from 'react-i18next';
import { Box, Button, CircularProgress, Stack, Typography } from '@mui/material';
import OpenInNewRoundedIcon from '@mui/icons-material/OpenInNewRounded';
import RefreshRoundedIcon from '@mui/icons-material/RefreshRounded';
import { useAuthStore } from '../../store/authStore';
import { BUILDER_PATH, builderReachable, openBuilderSession, probeBuilder } from './esphomeBuilder';

type State = 'checking' | 'available' | 'unavailable' | 'remote' | 'forbidden';

const SYSTEM_ADMIN = 'system.admin';

/**
 * ESPHome section of the settings page (ESP32 programme). The builder runs beside the house as shipped
 * upstream, but listens on no network port: it opens at /esphome/ through Domovoy, for the owner only, and
 * this card is the door — it hands the owner a builder pass (HttpOnly cookie) and links to the builder,
 * which then asks for no login of its own.
 */
export default function EsphomeBuilderCard() {
  const { t } = useTranslation('settings');
  const isOwner = useAuthStore((s) => s.hasPermission(SYSTEM_ADMIN));
  const reachable = builderReachable();
  const initial: State = !reachable ? 'remote' : !isOwner ? 'forbidden' : 'checking';
  const [state, setState] = useState<State>(initial);

  const check = useCallback(() => {
    if (!reachable || !isOwner) return;
    setState('checking');
    void (async () => {
      try {
        await openBuilderSession();
      } catch {
        setState('unavailable');
        return;
      }
      setState((await probeBuilder()) ? 'available' : 'unavailable');
    })();
  }, [reachable, isOwner]);

  useEffect(() => { check(); }, [check]);

  // Each click renews the pass, so a builder tab opened hours after this page loaded still gets in.
  const renew = () => { void openBuilderSession().catch(() => undefined); };

  if (state === 'remote') {
    return <Typography variant="body2" color="text.secondary">{t('esphome.remote')}</Typography>;
  }

  if (state === 'forbidden') {
    return <Typography variant="body2" color="text.secondary">{t('esphome.ownerOnly')}</Typography>;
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
          href={BUILDER_PATH}
          target="_blank"
          rel="noopener noreferrer"
          onClick={renew}
          variant="contained"
          size="small"
          startIcon={<OpenInNewRoundedIcon />}
          sx={{ mt: 1.5 }}
        >
          {t('esphome.open')}
        </Button>
        <Typography variant="caption" color="text.secondary" display="block" mt={1.5}>
          {t('esphome.accessHint')}
        </Typography>
      </Box>
    );
  }

  return (
    <Box>
      <Typography variant="body2">{t('esphome.unavailable')}</Typography>
      <Typography variant="caption" color="text.secondary" display="block" mt={1}>
        {t('esphome.enableHint')}
      </Typography>
      <Button size="small" startIcon={<RefreshRoundedIcon />} onClick={check} sx={{ mt: 1 }}>
        {t('esphome.recheck')}
      </Button>
    </Box>
  );
}
