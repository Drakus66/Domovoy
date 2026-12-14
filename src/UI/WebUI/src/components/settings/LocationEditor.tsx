// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

import { useCallback, useEffect, useState } from 'react';
import { useTranslation } from 'react-i18next';
import {
  Box, Button, FormControlLabel, IconButton, InputAdornment, LinearProgress, List, ListItemButton, ListItemText,
  Stack, Switch, TextField, Typography,
} from '@mui/material';
import SearchRoundedIcon from '@mui/icons-material/SearchRounded';
import SaveRoundedIcon from '@mui/icons-material/SaveRounded';
import { settingsApi, GeocodeResult, SiteLocation } from '../../api/settings';
import LocationMap from './LocationMap';
import { useSettingsDocument } from './useSettingsDocument';
import SettingsDocumentAlerts from './SettingsDocumentAlerts';

/**
 * Местоположение дома (Эпик 2K): поиск места, карта, ручной ввод координат и часовой пояс.
 *
 * Отдельный компонент, а не кусок страницы настроек: ввод в поле перерисовывал всю страницу вместе
 * с картой и десятком соседних секций. Загрузка — один раз при монтировании, без зависимости от
 * языка: смена языка раньше перечитывала документ и стирала несохранённые правки.
 */
export default function LocationEditor() {
  const { t } = useTranslation('settings');

  const [lat, setLat] = useState(55.7558);
  const [lon, setLon] = useState(37.6173);
  const [label, setLabel] = useState('');
  const [tzAuto, setTzAuto] = useState(true);
  const [tz, setTz] = useState<string>('');

  const [query, setQuery] = useState('');
  const [results, setResults] = useState<GeocodeResult[]>([]);
  const [searching, setSearching] = useState(false);
  const [noResults, setNoResults] = useState(false);

  const doc = useSettingsDocument<SiteLocation>(
    settingsApi.getLocation,
    () => settingsApi.saveLocation({
      latitude: lat,
      longitude: lon,
      label: label.trim() || null,
      timeZoneId: tz.trim() || null,
      timeZoneAuto: tzAuto,
    }),
    (loc) => {
      setLat(loc.latitude);
      setLon(loc.longitude);
      setLabel(loc.label ?? '');
      setTzAuto(loc.timeZoneAuto);
      setTz(loc.timeZoneId ?? '');
    },
  );
  const { touched, loading } = doc;

  // When coordinates change and the timezone is on auto, preview the offline-derived tz.
  useEffect(() => {
    if (!tzAuto || loading) return;
    let cancelled = false;
    settingsApi.getTimezone(lat, lon).then((id) => {
      if (!cancelled && id) setTz(id);
    }).catch(() => { /* offline: keep the last tz */ });
    return () => { cancelled = true; };
  }, [lat, lon, tzAuto, loading]);

  const pick = useCallback((newLat: number, newLon: number) => {
    setLat(Number(newLat.toFixed(5)));
    setLon(Number(newLon.toFixed(5)));
    touched();
  }, [touched]);

  const search = async () => {
    if (!query.trim()) return;
    setSearching(true); setNoResults(false); setResults([]);
    try {
      const hits = await settingsApi.geocode(query.trim());
      setResults(hits);
      setNoResults(hits.length === 0);
    } catch {
      setNoResults(true);
    } finally {
      setSearching(false);
    }
  };

  const choose = (r: GeocodeResult) => {
    pick(r.latitude, r.longitude);
    setLabel(r.label);
    setResults([]);
    setQuery('');
  };

  const coordsValid = lat >= -90 && lat <= 90 && lon >= -180 && lon <= 180;

  return (
    <Stack spacing={0}>
      {loading && <LinearProgress sx={{ mb: 2, borderRadius: 1 }} />}
      <Stack spacing={2} mb={doc.readOnly || doc.loadError || doc.saved || doc.saveError ? 2 : 0}>
        <SettingsDocumentAlerts doc={doc} savedText={t('location.saved')} />
      </Stack>

      {/* Place search (online-only; the fields below always work offline). */}
      <TextField
        fullWidth
        size="small"
        label={t('location.searchLabel')}
        placeholder={t('location.searchPlaceholder')}
        value={query}
        onChange={(e) => setQuery(e.target.value)}
        onKeyDown={(e) => { if (e.key === 'Enter') { e.preventDefault(); search(); } }}
        InputProps={{
          endAdornment: (
            <InputAdornment position="end">
              <IconButton aria-label={t('location.searchAction')} onClick={search} disabled={searching} edge="end">
                <SearchRoundedIcon />
              </IconButton>
            </InputAdornment>
          ),
        }}
      />
      {searching && <LinearProgress sx={{ mt: 1, borderRadius: 1 }} />}
      {noResults && (
        <Typography variant="caption" color="text.secondary" sx={{ mt: 1, display: 'block' }}>
          {t('location.noResults')}
        </Typography>
      )}
      {results.length > 0 && (
        <List dense sx={{ mt: 1, border: '1px solid', borderColor: 'divider', borderRadius: 1 }}>
          {results.map((r, i) => (
            <ListItemButton key={`${r.latitude},${r.longitude},${i}`} onClick={() => choose(r)}>
              <ListItemText
                primary={r.label}
                secondary={`${r.latitude.toFixed(4)}, ${r.longitude.toFixed(4)}`}
                primaryTypographyProps={{ variant: 'body2' }}
              />
            </ListItemButton>
          ))}
        </List>
      )}

      <Box sx={{ mt: 2 }}>
        <LocationMap latitude={lat} longitude={lon} onPick={pick} />
      </Box>

      {/* Manual entry — the offline path. */}
      <Stack direction={{ xs: 'column', sm: 'row' }} spacing={2} sx={{ mt: 2 }}>
        <TextField
          type="number"
          size="small"
          label={t('location.latitude')}
          value={lat}
          onChange={(e) => { setLat(Number(e.target.value)); touched(); }}
          inputProps={{ step: 0.0001, min: -90, max: 90 }}
          fullWidth
        />
        <TextField
          type="number"
          size="small"
          label={t('location.longitude')}
          value={lon}
          onChange={(e) => { setLon(Number(e.target.value)); touched(); }}
          inputProps={{ step: 0.0001, min: -180, max: 180 }}
          fullWidth
        />
      </Stack>

      <TextField
        size="small"
        label={t('location.label')}
        value={label}
        onChange={(e) => { setLabel(e.target.value); touched(); }}
        sx={{ mt: 2 }}
        fullWidth
      />

      {/* Timezone — auto (offline, from coordinates) with a manual override. */}
      <Stack direction={{ xs: 'column', sm: 'row' }} spacing={2} alignItems={{ sm: 'center' }} sx={{ mt: 2 }}>
        <FormControlLabel
          control={<Switch checked={tzAuto} onChange={(e) => { setTzAuto(e.target.checked); touched(); }} />}
          label={t('location.tzAuto')}
        />
        <TextField
          size="small"
          label={t('location.timezone')}
          value={tz}
          onChange={(e) => { setTz(e.target.value); touched(); }}
          disabled={tzAuto}
          fullWidth
        />
      </Stack>

      <Box sx={{ mt: 2, display: 'flex', justifyContent: 'flex-end' }}>
        <Button
          variant="contained"
          startIcon={<SaveRoundedIcon />}
          onClick={doc.save}
          disabled={doc.saving || !doc.canSave || !coordsValid}
        >
          {t('location.save')}
        </Button>
      </Box>
    </Stack>
  );
}
