// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

import { useState } from 'react';
import { useTranslation } from 'react-i18next';
import {
  Alert, Box, Button, Chip, IconButton, LinearProgress, Stack, TextField, ToggleButton, ToggleButtonGroup,
  Typography,
} from '@mui/material';
import SaveRoundedIcon from '@mui/icons-material/SaveRounded';
import AddRoundedIcon from '@mui/icons-material/AddRounded';
import DownloadRoundedIcon from '@mui/icons-material/DownloadRounded';
import { settingsApi, CalendarSettings } from '../../api/settings';
import { apiErrorMessage } from '../../api/errors';
import { useSettingsDocument } from './useSettingsDocument';
import SettingsDocumentAlerts from './SettingsDocumentAlerts';

// Weekday toggles, ordered Mon→Sun; values are System.DayOfWeek ints (0=Sun…6=Sat), matching the backend.
const WEEKDAYS: { value: number; key: string }[] = [
  { value: 1, key: 'mon' }, { value: 2, key: 'tue' }, { value: 3, key: 'wed' },
  { value: 4, key: 'thu' }, { value: 5, key: 'fri' }, { value: 6, key: 'sat' }, { value: 0, key: 'sun' },
];

/** Календарный датчик (Эпик 2L): выходные дни недели, праздники и необязательный импорт праздников. */
export default function CalendarEditor() {
  const { t } = useTranslation('settings');

  const [weekendDays, setWeekendDays] = useState<number[]>([6, 0]);
  const [holidays, setHolidays] = useState<string[]>([]);
  const [newHoliday, setNewHoliday] = useState('');
  const [country, setCountry] = useState('');
  const [year, setYear] = useState(new Date().getFullYear());
  const [importing, setImporting] = useState(false);
  const [importError, setImportError] = useState<string | null>(null);

  const doc = useSettingsDocument<CalendarSettings>(
    settingsApi.getCalendar,
    () => settingsApi.saveCalendar({ weekendDays, holidays }),
    (c) => {
      setWeekendDays(c.weekendDays ?? [6, 0]);
      setHolidays(c.holidays ?? []);
    },
  );
  const { touched } = doc;

  const toggleWeekend = (_: unknown, next: number[]) => { setWeekendDays(next); touched(); };

  const addHoliday = () => {
    if (!/^\d{4}-\d{2}-\d{2}$/.test(newHoliday) || holidays.includes(newHoliday)) return;
    setHolidays([...holidays, newHoliday].sort());
    setNewHoliday('');
    touched();
  };

  const removeHoliday = (d: string) => { setHolidays(holidays.filter((h) => h !== d)); touched(); };

  const importHolidays = async () => {
    if (!country.trim()) return;
    setImporting(true); setImportError(null); touched();
    try {
      const r = await settingsApi.importHolidays(country.trim(), year);
      setHolidays(r.settings.holidays);
    } catch (err) {
      setImportError(apiErrorMessage(err, t('calendar.importError')));
    } finally {
      setImporting(false);
    }
  };

  return (
    <Box>
      <Stack spacing={2} mb={doc.readOnly || doc.loadError || doc.saved || doc.saveError || importError ? 2 : 0}>
        <SettingsDocumentAlerts doc={doc} savedText={t('calendar.saved')} />
        {importError && <Alert severity="warning" onClose={() => setImportError(null)}>{importError}</Alert>}
      </Stack>

      {/* Weekend weekdays */}
      <Typography variant="body2" fontWeight={600} mb={1}>{t('calendar.weekend')}</Typography>
      <ToggleButtonGroup value={weekendDays} onChange={toggleWeekend} size="small" sx={{ flexWrap: 'wrap' }}>
        {WEEKDAYS.map((d) => (
          <ToggleButton key={d.value} value={d.value} sx={{ px: 1.5 }}>
            {t(`calendar.days.${d.key}`)}
          </ToggleButton>
        ))}
      </ToggleButtonGroup>

      {/* Holidays */}
      <Typography variant="body2" fontWeight={600} mt={2.5} mb={1}>{t('calendar.holidays')}</Typography>
      {holidays.length > 0 ? (
        <Stack direction="row" spacing={1} flexWrap="wrap" useFlexGap mb={1.5}>
          {holidays.map((d) => (
            <Chip key={d} label={d} onDelete={() => removeHoliday(d)} size="small" />
          ))}
        </Stack>
      ) : (
        <Typography variant="caption" color="text.secondary" display="block" mb={1.5}>
          {t('calendar.noHolidays')}
        </Typography>
      )}
      <Stack direction="row" spacing={1} alignItems="center">
        <TextField
          type="date"
          size="small"
          label={t('calendar.addHoliday')}
          InputLabelProps={{ shrink: true }}
          value={newHoliday}
          onChange={(e) => setNewHoliday(e.target.value)}
        />
        <IconButton aria-label={t('calendar.addHoliday')} onClick={addHoliday} disabled={!newHoliday}>
          <AddRoundedIcon />
        </IconButton>
      </Stack>

      {/* Optional online import */}
      <Stack direction={{ xs: 'column', sm: 'row' }} spacing={1} alignItems={{ sm: 'center' }} sx={{ mt: 2 }}>
        <TextField
          size="small"
          label={t('calendar.country')}
          placeholder="RU, DE, US…"
          value={country}
          onChange={(e) => setCountry(e.target.value)}
          sx={{ width: 140 }}
        />
        <TextField
          type="number"
          size="small"
          label={t('calendar.year')}
          value={year}
          onChange={(e) => setYear(Number(e.target.value))}
          sx={{ width: 120 }}
        />
        <Button
          variant="outlined"
          startIcon={<DownloadRoundedIcon />}
          onClick={importHolidays}
          disabled={importing || !country.trim() || !doc.canSave}
        >
          {t('calendar.import')}
        </Button>
      </Stack>
      {importing && <LinearProgress sx={{ mt: 1, borderRadius: 1 }} />}

      <Box sx={{ mt: 2, display: 'flex', justifyContent: 'flex-end' }}>
        <Button
          variant="contained"
          startIcon={<SaveRoundedIcon />}
          onClick={doc.save}
          disabled={doc.saving || !doc.canSave}
        >
          {t('calendar.save')}
        </Button>
      </Box>
    </Box>
  );
}
