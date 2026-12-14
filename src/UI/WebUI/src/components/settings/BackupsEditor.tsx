// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

import { ChangeEvent, useCallback, useEffect, useState } from 'react';
import { useTranslation } from 'react-i18next';
import i18n from 'i18next';
import {
  Alert, Box, Button, FormControlLabel, IconButton, LinearProgress, List, ListItem, ListItemText, Stack, Switch,
  TextField, Typography,
} from '@mui/material';
import SaveRoundedIcon from '@mui/icons-material/SaveRounded';
import DownloadRoundedIcon from '@mui/icons-material/DownloadRounded';
import BackupRoundedIcon from '@mui/icons-material/BackupRounded';
import RestoreRoundedIcon from '@mui/icons-material/RestoreRounded';
import DeleteOutlineRoundedIcon from '@mui/icons-material/DeleteOutlineRounded';
import UploadFileRoundedIcon from '@mui/icons-material/UploadFileRounded';
import { backupsApi, BackupListItem, BackupSettings } from '../../api/backups';
import { apiErrorMessage, httpStatus } from '../../api/errors';
import { confirmAction } from '../../store/confirmStore';

// i18n.t вне хука: loadBackups стабилен ([]), а текст нужен в момент ошибки на текущем языке.
const i18nLoadError = () => i18n.t('settings:errors.loadDocument');

function formatBytes(n: number): string {
  if (n >= 1024 ** 3) return `${(n / 1024 ** 3).toFixed(1)} GB`;
  if (n >= 1024 ** 2) return `${(n / 1024 ** 2).toFixed(1)} MB`;
  if (n >= 1024) return `${Math.round(n / 1024)} KB`;
  return `${n} B`;
}

/**
 * Бэкапы (Эпик 3A): расписание и хранение, ручной запуск, загрузка бандла с другого хоста и список
 * бандлов. Расписание сохраняется только после успешной загрузки текущего — иначе сбой сети
 * подменял бы настоящие настройки умолчаниями формы.
 */
export default function BackupsEditor() {
  const { t } = useTranslation('settings');

  const [backupEnabled, setBackupEnabled] = useState(true);
  const [backupTime, setBackupTime] = useState('03:30');
  const [backupKeep, setBackupKeep] = useState(7);
  const [backupStatus, setBackupStatus] = useState<BackupSettings | null>(null);
  const [settingsLoaded, setSettingsLoaded] = useState(false);
  const [backups, setBackups] = useState<BackupListItem[]>([]);
  const [backupSaving, setBackupSaving] = useState(false);
  const [backupBusy, setBackupBusy] = useState(false);
  const [notice, setNotice] = useState<string | null>(null);
  const [error, setError] = useState<string | null>(null);

  const loadBackups = useCallback(() => {
    backupsApi
      .getSettings()
      .then((s) => {
        setBackupEnabled(s.enabled);
        setBackupTime(s.time);
        setBackupKeep(s.keepCount);
        setBackupStatus(s);
        setSettingsLoaded(true);
      })
      .catch((err) => {
        if (httpStatus(err) === 404) setSettingsLoaded(true);
        else setError(apiErrorMessage(err, i18nLoadError()));
      });
    backupsApi.list().then(setBackups).catch(() => setBackups([]));
  }, []);

  useEffect(() => { loadBackups(); }, [loadBackups]);

  const backupErrorOf = (e: unknown) =>
    httpStatus(e) === 409 ? t('backups.busy') : apiErrorMessage(e, t('backups.error'));

  const begin = () => { setError(null); setNotice(null); };

  const saveBackupSettings = async () => {
    if (!settingsLoaded) return;
    setBackupSaving(true); begin();
    try {
      const s = await backupsApi.saveSettings({ enabled: backupEnabled, time: backupTime, keepCount: backupKeep });
      setBackupStatus(s);
      setNotice(t('backups.saved'));
    } catch (e) {
      setError(apiErrorMessage(e, t('errors.save')));
    } finally {
      setBackupSaving(false);
    }
  };

  const runBackup = async () => {
    setBackupBusy(true); begin();
    try {
      const r = await backupsApi.runNow();
      setNotice(t('backups.ran', { file: r.file }));
      loadBackups();
    } catch (e) {
      setError(backupErrorOf(e));
    } finally {
      setBackupBusy(false);
    }
  };

  const restoreBackup = async (file: string) => {
    if (!await confirmAction({ message: t('backups.restoreConfirm', { file }) })) return;
    setBackupBusy(true); begin();
    try {
      const r = await backupsApi.restore(file);
      setNotice(t('backups.restored', { file, documents: r.documents }));
    } catch (e) {
      setError(backupErrorOf(e));
    } finally {
      setBackupBusy(false);
    }
  };

  const deleteBackup = async (file: string) => {
    if (!await confirmAction({ message: t('backups.deleteConfirm', { file }) })) return;
    begin();
    try {
      await backupsApi.remove(file);
      loadBackups();
    } catch (e) {
      setError(apiErrorMessage(e, t('backups.error')));
    }
  };

  const downloadBackup = async (file: string) => {
    begin();
    try {
      await backupsApi.download(file);
    } catch (e) {
      setError(apiErrorMessage(e, t('backups.downloadError')));
    }
  };

  const uploadBackup = async (e: ChangeEvent<HTMLInputElement>) => {
    const file = e.target.files?.[0];
    e.target.value = '';
    if (!file) return;
    setBackupBusy(true); begin();
    try {
      const r = await backupsApi.upload(file);
      setNotice(t('backups.uploaded', { file: r.file }));
      loadBackups();
    } catch (err) {
      setError(backupErrorOf(err));
    } finally {
      setBackupBusy(false);
    }
  };

  const backupLastRunText = !backupStatus?.lastRunAt
    ? t('backups.lastRunNever')
    : backupStatus.lastResult === 'error'
      ? t('backups.lastRunError', {
          time: new Date(backupStatus.lastRunAt).toLocaleString(),
          error: backupStatus.lastError ?? '',
        })
      : t('backups.lastRun', {
          time: new Date(backupStatus.lastRunAt).toLocaleString(),
          file: backupStatus.lastFile ?? '',
        });

  return (
    <Box>
      {notice && <Alert severity="success" sx={{ mb: 2 }} onClose={() => setNotice(null)}>{notice}</Alert>}
      {error && <Alert severity="warning" sx={{ mb: 2 }} onClose={() => setError(null)}>{error}</Alert>}

      {/* Schedule + retention */}
      <Stack direction={{ xs: 'column', sm: 'row' }} spacing={2} alignItems={{ sm: 'center' }}>
        <FormControlLabel
          control={<Switch checked={backupEnabled} onChange={(e) => setBackupEnabled(e.target.checked)} />}
          label={t('backups.auto')}
        />
        <TextField
          type="time"
          size="small"
          label={t('backups.time')}
          value={backupTime}
          onChange={(e) => setBackupTime(e.target.value)}
          InputLabelProps={{ shrink: true }}
          sx={{ width: 130 }}
        />
        <TextField
          type="number"
          size="small"
          label={t('backups.keep')}
          value={backupKeep}
          onChange={(e) => setBackupKeep(Number(e.target.value))}
          inputProps={{ min: 1, max: 365 }}
          sx={{ width: 130 }}
        />
        <Box sx={{ flex: 1 }} />
        <Button
          variant="outlined"
          startIcon={<SaveRoundedIcon />}
          onClick={saveBackupSettings}
          disabled={backupSaving || !settingsLoaded || !backupTime || backupKeep < 1}
        >
          {t('backups.save')}
        </Button>
      </Stack>
      <Typography variant="caption" color="text.secondary" display="block" mt={1}>
        {backupLastRunText}
      </Typography>

      {/* Manual run + host-migration upload */}
      <Stack direction="row" spacing={1} sx={{ mt: 2 }} flexWrap="wrap" useFlexGap>
        <Button
          variant="contained"
          startIcon={<BackupRoundedIcon />}
          onClick={runBackup}
          disabled={backupBusy}
        >
          {t('backups.runNow')}
        </Button>
        <Button variant="outlined" component="label" startIcon={<UploadFileRoundedIcon />} disabled={backupBusy}>
          {t('backups.upload')}
          <input type="file" accept=".zip" hidden onChange={uploadBackup} />
        </Button>
      </Stack>
      {backupBusy && <LinearProgress sx={{ mt: 1, borderRadius: 1 }} />}

      {/* Bundle list */}
      <Typography variant="body2" fontWeight={600} mt={2.5} mb={1}>{t('backups.list')}</Typography>
      {backups.length === 0 ? (
        <Typography variant="caption" color="text.secondary" display="block">{t('backups.empty')}</Typography>
      ) : (
        <List dense sx={{ border: '1px solid', borderColor: 'divider', borderRadius: 1 }}>
          {backups.map((b) => (
            <ListItem
              key={b.fileName}
              secondaryAction={
                <Stack direction="row" spacing={0.5}>
                  <IconButton
                    onClick={() => downloadBackup(b.fileName)}
                    aria-label={t('backups.download')}
                    size="small"
                  >
                    <DownloadRoundedIcon fontSize="small" />
                  </IconButton>
                  <IconButton
                    onClick={() => restoreBackup(b.fileName)}
                    aria-label={t('backups.restore')}
                    size="small"
                    disabled={backupBusy || !b.valid}
                  >
                    <RestoreRoundedIcon fontSize="small" />
                  </IconButton>
                  <IconButton
                    onClick={() => deleteBackup(b.fileName)}
                    aria-label={t('backups.delete')}
                    size="small"
                    disabled={backupBusy}
                  >
                    <DeleteOutlineRoundedIcon fontSize="small" />
                  </IconButton>
                </Stack>
              }
            >
              <ListItemText
                primary={b.fileName}
                secondary={[
                  new Date(b.createdAt).toLocaleString(),
                  formatBytes(b.sizeBytes),
                  b.reason ? t(`backups.reason.${b.reason}`, { defaultValue: b.reason }) : null,
                  b.esphomeFiles ? t('backups.esphomeFiles', { count: b.esphomeFiles }) : null,
                  b.valid ? null : t('backups.invalid'),
                ].filter(Boolean).join(' · ')}
                primaryTypographyProps={{ variant: 'body2', sx: { wordBreak: 'break-all', pr: 10 } }}
              />
            </ListItem>
          ))}
        </List>
      )}
      {/* ESPHome configs ride in the bundle with the boards' keys in the clear (ESP32 programme, step 0). */}
      {backups.some((b) => (b.esphomeFiles ?? 0) > 0) && (
        <Alert severity="warning" sx={{ mt: 1.5 }}>{t('backups.esphomeSecrets')}</Alert>
      )}
    </Box>
  );
}
