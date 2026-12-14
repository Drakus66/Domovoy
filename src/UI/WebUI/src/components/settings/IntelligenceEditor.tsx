// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

import { useState } from 'react';
import { useTranslation } from 'react-i18next';
import { Box, Button, FormControlLabel, Stack, Switch, TextField, Typography } from '@mui/material';
import SaveRoundedIcon from '@mui/icons-material/SaveRounded';
import { mlApi } from '../../api/ml';
import { useSettingsDocument } from './useSettingsDocument';
import SettingsDocumentAlerts from './SettingsDocumentAlerts';

/**
 * Intelligence-layer switches (roadmap Epic 3I). Mirrors LoadManagementEditor: self-contained GET/PUT of the
 * ml_settings document. The master switch turns the whole ML layer off (training, model serving, all
 * proposers); the proposals switch silences just the proactive suggestions while learning keeps running; the
 * maturity gate holds the proposers back until enough history has accrued on a fresh install.
 */
export default function IntelligenceEditor() {
  const { t } = useTranslation('settings');
  const [enabled, setEnabled] = useState(true);
  const [proposalsEnabled, setProposalsEnabled] = useState(true);
  const [minHistoryDays, setMinHistoryDays] = useState(7);

  const doc = useSettingsDocument(
    mlApi.getSettings,
    () => mlApi.saveSettings({ enabled, proposalsEnabled, minHistoryDays }),
    (s) => { setEnabled(s.enabled); setProposalsEnabled(s.proposalsEnabled); setMinHistoryDays(s.minHistoryDays); },
    { permission: 'models.manage' },
  );
  const { touched } = doc;

  return (
    <Stack spacing={2}>
      <SettingsDocumentAlerts doc={doc} savedText={t('intelligence.saved')} />

      <FormControlLabel
        control={<Switch checked={enabled} onChange={(e) => { setEnabled(e.target.checked); touched(); }} />}
        label={t('intelligence.enabled')}
      />
      <Typography variant="caption" color="text.secondary" sx={{ mt: -1.5, ml: 6 }}>
        {t('intelligence.enabledHint')}
      </Typography>

      <FormControlLabel
        control={
          <Switch
            checked={enabled && proposalsEnabled}
            disabled={!enabled}
            onChange={(e) => { setProposalsEnabled(e.target.checked); touched(); }}
          />
        }
        label={t('intelligence.proposals')}
      />
      <Typography variant="caption" color="text.secondary" sx={{ mt: -1.5, ml: 6 }}>
        {t('intelligence.proposalsHint')}
      </Typography>

      <Box>
        <TextField
          label={t('intelligence.minHistoryDays')}
          type="number"
          size="small"
          value={minHistoryDays}
          disabled={!enabled}
          onChange={(e) => { setMinHistoryDays(Math.max(0, Number(e.target.value))); touched(); }}
          inputProps={{ min: 0, max: 365 }}
          sx={{ width: 200 }}
        />
        <Typography variant="caption" color="text.secondary" display="block" sx={{ mt: 0.5 }}>
          {t('intelligence.minHistoryDaysHint')}
        </Typography>
      </Box>

      <Box>
        <Button variant="contained" startIcon={<SaveRoundedIcon />} onClick={doc.save} disabled={doc.saving || !doc.canSave}>
          {t('intelligence.save')}
        </Button>
      </Box>
    </Stack>
  );
}
