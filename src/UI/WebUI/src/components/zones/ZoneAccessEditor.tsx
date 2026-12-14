// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

import { useTranslation } from 'react-i18next';
import {
  Box, Checkbox, FormControlLabel, ListItemText, MenuItem, Radio, RadioGroup, Stack, Switch, TextField, Typography,
} from '@mui/material';
import type { ZoneAccess } from '../../api/zones';
import type { User } from '../../api/security';
import { DEFAULT_ZONE_ACCESS } from './zoneAccess';

/**
 * "Who may control" block of the zone dialog (assistant phase 1). A zone either inherits its parent's rule
 * or has its own: guests yes/no, every resident with the control right or only the selected ones. The owner
 * is admitted everywhere regardless, which is why the owner never appears as a choice here.
 */
export default function ZoneAccessEditor({
  value, onChange, users, hasParent,
}: {
  /** null = inherit from the parent zone (or the house default at the top level). */
  value: ZoneAccess | null;
  onChange: (next: ZoneAccess | null) => void;
  users: User[];
  hasParent: boolean;
}) {
  const { t } = useTranslation('zones');
  const own = value !== null;

  return (
    <Box>
      <Typography variant="subtitle2" fontWeight={700}>{t('access.title')}</Typography>
      <Typography variant="caption" color="text.secondary" display="block" mb={1}>{t('access.hint')}</Typography>

      <RadioGroup
        value={own ? 'own' : 'inherit'}
        onChange={(e) => onChange(e.target.value === 'own' ? { ...DEFAULT_ZONE_ACCESS } : null)}
      >
        <FormControlLabel value="inherit" control={<Radio size="small" />}
          label={hasParent ? t('access.inherit') : t('access.inheritTop')} />
        <FormControlLabel value="own" control={<Radio size="small" />} label={t('access.own')} />
      </RadioGroup>

      {value && (
        <Stack spacing={1.5} mt={1} pl={{ xs: 0, sm: 4 }}>
          <FormControlLabel
            control={(
              <Switch
                checked={value.allowGuests}
                onChange={(e) => onChange({ ...value, allowGuests: e.target.checked })}
              />
            )}
            label={t('access.guests')}
          />
          <TextField
            select size="small" label={t('access.residents')} value={value.residents} sx={{ maxWidth: 280 }}
            onChange={(e) => onChange({ ...value, residents: e.target.value as ZoneAccess['residents'] })}
          >
            <MenuItem value="all">{t('access.residentsAll')}</MenuItem>
            <MenuItem value="selected">{t('access.residentsSelected')}</MenuItem>
          </TextField>
          {value.residents === 'selected' && (
            users.length === 0 ? (
              <Typography variant="body2" color="text.secondary">{t('access.noUsers')}</Typography>
            ) : (
              <TextField
                select size="small" label={t('access.users')} fullWidth
                SelectProps={{
                  multiple: true,
                  renderValue: (selected) => (selected as string[])
                    .map((id) => users.find((u) => u.id === id)?.displayName ?? id).join(', '),
                }}
                value={value.userIds}
                onChange={(e) => {
                  const next = e.target.value as unknown as string[] | string;
                  onChange({ ...value, userIds: typeof next === 'string' ? next.split(',') : next });
                }}
              >
                {users.map((u) => (
                  <MenuItem key={u.id} value={u.id}>
                    <Checkbox size="small" checked={value.userIds.includes(u.id)} />
                    <ListItemText primary={u.displayName} />
                  </MenuItem>
                ))}
              </TextField>
            )
          )}
        </Stack>
      )}
    </Box>
  );
}
