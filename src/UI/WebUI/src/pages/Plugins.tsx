// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

import { useCallback, useEffect, useRef, useState } from 'react';
import { useTranslation } from 'react-i18next';
import i18n from 'i18next';
import {
  Container, Box, Typography, Stack, Button, LinearProgress, Alert, Card, CardContent,
  Chip, Tooltip,
} from '@mui/material';
import ExtensionRoundedIcon from '@mui/icons-material/ExtensionRounded';
import PlayArrowRoundedIcon from '@mui/icons-material/PlayArrowRounded';
import StopRoundedIcon from '@mui/icons-material/StopRounded';
import MemoryRoundedIcon from '@mui/icons-material/MemoryRounded';
import UploadRoundedIcon from '@mui/icons-material/UploadRounded';
import DeleteOutlineRoundedIcon from '@mui/icons-material/DeleteOutlineRounded';
import SettingsRoundedIcon from '@mui/icons-material/SettingsRounded';
import ReceiptLongRoundedIcon from '@mui/icons-material/ReceiptLongRounded';
import { pluginsApi, Plugin, PluginStatus, HostResources } from '../api/plugins';
import PluginSettingsDialog from '../components/plugins/PluginSettingsDialog';
import PluginLogDialog from '../components/plugins/PluginLogDialog';
import { confirmAction } from '../store/confirmStore';
import { apiErrorMessage } from '../api/errors';
import { useCan } from '../store/permissions';

const STATUS_COLOR: Record<PluginStatus, 'success' | 'warning' | 'error' | 'info' | 'default'> = {
  Running: 'success', Starting: 'info', Blocked: 'warning', Failed: 'error',
  Disabled: 'default', Stopped: 'default', Discovered: 'default',
};

const reqText = (r: Plugin['resources']): string => {
  const parts: string[] = [];
  if (r.cpuCores) parts.push(i18n.t('plugins:resources.cores', { count: r.cpuCores }));
  if (r.memoryMb) parts.push(i18n.t('plugins:resources.memoryMb', { memoryMb: r.memoryMb }));
  if (r.gpu) parts.push(i18n.t('plugins:resources.gpu'));
  if (r.internet) parts.push(i18n.t('plugins:resources.internet'));
  return parts.length ? parts.join(' · ') : i18n.t('plugins:resources.none');
};

/** One line of what the plugin may touch — its credentials are issued from exactly this. */
const accessText = (p: Plugin, t: (key: string, options?: Record<string, unknown>) => string): string => {
  const a = p.access!;
  const parts: string[] = [
    t('access.bus', { publish: a.bus.publish.length, subscribe: a.bus.subscribe.length }),
  ];
  if (a.mqtt.publish.length || a.mqtt.subscribe.length)
    parts.push(t('access.mqtt', { topics: [...a.mqtt.publish, ...a.mqtt.subscribe].length }));
  if (a.gateway.length) parts.push(t('access.gateway', { scopes: a.gateway.join(', ') }));
  if (a.deviceSources.length) parts.push(t('access.sources', { sources: a.deviceSources.join(', ') }));
  parts.push(p.uid != null ? t('access.isolated', { uid: p.uid }) : t('access.shared'));
  return parts.join(' · ');
};

export default function Plugins() {
  const { t } = useTranslation('plugins');
  const [plugins, setPlugins] = useState<Plugin[]>([]);
  const [host, setHost] = useState<HostResources | null>(null);
  const [loading, setLoading] = useState(true);
  // Ошибка опроса и ошибка действия — раздельно: раньше каждый опрос (раз в 5 с) начинал с
  // setError(null) и стирал «не удалось остановить плагин» раньше, чем его успевали прочитать.
  const [loadError, setLoadError] = useState<string | null>(null);
  const [error, setError] = useState<string | null>(null);
  // Установка, запуск, остановка и удаление — право plugins.manage (иначе шлюз ответит 403).
  const canManage = useCan('plugins.manage');
  const [info, setInfo] = useState<string | null>(null);
  const [busy, setBusy] = useState<string | null>(null);
  const [installing, setInstalling] = useState(false);
  const [settingsFor, setSettingsFor] = useState<Plugin | null>(null);
  const [logsFor, setLogsFor] = useState<Plugin | null>(null);
  const fileInputRef = useRef<HTMLInputElement>(null);

  const load = useCallback(async () => {
    try {
      const res = await pluginsApi.getPlugins();
      setPlugins(res.plugins);
      setHost(res.host);
      setLoadError(null);
    } catch (err) {
      setLoadError(apiErrorMessage(err, i18n.t('plugins:errors.load')));
    } finally {
      setLoading(false);
    }
  }, []);

  useEffect(() => { load(); }, [load]);
  // Status changes as processes start/stop/crash — refresh periodically (but not in a hidden tab).
  useEffect(() => {
    const id = setInterval(() => { if (!document.hidden) load(); }, 5000);
    return () => clearInterval(id);
  }, [load]);

  const act = async (p: Plugin, action: 'start' | 'stop') => {
    setBusy(p.id);
    setError(null);
    try {
      await (action === 'start' ? pluginsApi.start(p.id) : pluginsApi.stop(p.id));
      await load();
    } catch (err) {
      setError(apiErrorMessage(err, t(action === 'start' ? 'errors.start' : 'errors.stop', { name: p.name })));
    } finally {
      setBusy(null);
    }
  };

  const onPickFile = () => fileInputRef.current?.click();

  const onFileSelected = async (e: React.ChangeEvent<HTMLInputElement>) => {
    const file = e.target.files?.[0];
    e.target.value = ''; // allow re-selecting the same file
    if (!file) return;

    setInstalling(true);
    setError(null);
    setInfo(null);
    try {
      const res = await pluginsApi.install(file);
      setInfo(t('install.success', { name: res.plugin?.name ?? file.name }));
      await load();
    } catch (err: unknown) {
      const detail =
        (err as { response?: { data?: { result?: string } } })?.response?.data?.result;
      setError(detail ? t('install.failedDetail', { detail }) : apiErrorMessage(err, t('errors.install')));
    } finally {
      setInstalling(false);
    }
  };

  const uninstall = async (p: Plugin) => {
    if (!await confirmAction({ message: t('uninstall.confirm', { name: p.name }) })) return;
    setBusy(p.id);
    setError(null);
    try {
      await pluginsApi.uninstall(p.id);
      setInfo(t('uninstall.success', { name: p.name }));
      await load();
    } catch (err) {
      setError(apiErrorMessage(err, t('errors.uninstall', { name: p.name })));
    } finally {
      setBusy(null);
    }
  };

  const canStart = (s: PluginStatus) => s === 'Stopped' || s === 'Failed' || s === 'Discovered';
  const canStop = (s: PluginStatus) => s === 'Running' || s === 'Starting';

  return (
    <Container maxWidth="lg">
      <Box py={{ xs: 3, md: 4 }}>
        <Stack direction="row" alignItems="center" justifyContent="space-between" mb={1}>
          <Box>
            <Typography variant="h4" component="h1" fontWeight={700}>{t('title')}</Typography>
            <Typography variant="caption" color="text.secondary">
              {t('subtitle')}
            </Typography>
          </Box>
          <Tooltip title={t('install.hint')}>
            <span>
              <Button
                variant="contained" startIcon={<UploadRoundedIcon />}
                disabled={installing || !canManage} onClick={onPickFile}
              >
                {installing ? t('install.installing') : t('install.button')}
              </Button>
            </span>
          </Tooltip>
          <input
            ref={fileInputRef} type="file" accept=".zip,application/zip"
            hidden onChange={onFileSelected}
          />
        </Stack>

        {host && (
          <Chip
            icon={<MemoryRoundedIcon />} variant="outlined" sx={{ mb: 2 }}
            label={t('host', {
              cores: host.cpuCores,
              memoryMb: host.memoryMb,
              gpu: host.gpu ? t('yes') : t('no'),
              internet: host.internet ? t('yes') : t('no'),
            })}
          />
        )}

        {(loading || installing) && <LinearProgress sx={{ mb: 2, borderRadius: 1 }} />}
        {loadError && <Alert severity="warning" sx={{ mb: 2 }}>{loadError}</Alert>}
        {error && <Alert severity="warning" sx={{ mb: 2 }} onClose={() => setError(null)}>{error}</Alert>}
        {info && <Alert severity="success" sx={{ mb: 2 }} onClose={() => setInfo(null)}>{info}</Alert>}

        {plugins.length === 0 && !loading ? (
          <Box textAlign="center" py={8}>
            <ExtensionRoundedIcon sx={{ fontSize: 64, color: 'text.disabled', mb: 2 }} />
            <Typography color="text.secondary">
              {t('empty')}
            </Typography>
          </Box>
        ) : (
          <Stack spacing={1.5}>
            {plugins.map((p) => (
              <Card key={p.id} variant="outlined">
                <CardContent sx={{ display: 'flex', alignItems: 'center', gap: 2, py: 1.5, '&:last-child': { pb: 1.5 } }}>
                  <ExtensionRoundedIcon color="primary" />
                  <Box flex={1} minWidth={0}>
                    <Stack direction="row" spacing={1} alignItems="center" flexWrap="wrap" useFlexGap mb={0.25}>
                      <Typography fontWeight={700}>{p.name}</Typography>
                      <Typography variant="caption" color="text.secondary">{t('version', { version: p.version })}</Typography>
                      <Chip size="small" variant="outlined" color={STATUS_COLOR[p.status]} label={t(`status.${p.status}`)} />
                      {p.access && !p.access.declared && (
                        <Tooltip title={t('access.undeclaredHint')}>
                          <Chip size="small" variant="outlined" color="warning" label={t('access.undeclared')} />
                        </Tooltip>
                      )}
                    </Stack>
                    {p.description && (
                      <Typography variant="body2" color="text.secondary">{p.description}</Typography>
                    )}
                    <Typography variant="caption" color="text.secondary">
                      {t('needs', { resources: reqText(p.resources) })}
                      {p.providedCapabilities.length > 0 && t('provides', { capabilities: p.providedCapabilities.join(', ') })}
                      {p.detail ? ` · ${p.detail}` : ''}
                    </Typography>
                    {p.access && (
                      <Typography variant="caption" color="text.secondary" component="div">
                        {accessText(p, t)}
                      </Typography>
                    )}
                  </Box>
                  {canStart(p.status) && (
                    <Tooltip title={t('actions.start')}>
                      <span>
                        <Button size="small" startIcon={<PlayArrowRoundedIcon />} disabled={busy === p.id || !canManage}
                          onClick={() => act(p, 'start')}>{t('actions.start')}</Button>
                      </span>
                    </Tooltip>
                  )}
                  {canStop(p.status) && (
                    <Tooltip title={t('actions.stop')}>
                      <span>
                        <Button size="small" color="warning" startIcon={<StopRoundedIcon />} disabled={busy === p.id || !canManage}
                          onClick={() => act(p, 'stop')}>{t('actions.stop')}</Button>
                      </span>
                    </Tooltip>
                  )}
                  <Tooltip title={t('logs.button')}>
                    <span>
                      <Button size="small" startIcon={<ReceiptLongRoundedIcon />}
                        onClick={() => setLogsFor(p)}>{t('logs.button')}</Button>
                    </span>
                  </Tooltip>
                  {p.hasSettings && (
                    <Tooltip title={t('settings.button')}>
                      <span>
                        <Button size="small" startIcon={<SettingsRoundedIcon />}
                          onClick={() => setSettingsFor(p)}>{t('settings.button')}</Button>
                      </span>
                    </Tooltip>
                  )}
                  <Tooltip title={t('actions.uninstall')}>
                    <span>
                      <Button size="small" color="error" startIcon={<DeleteOutlineRoundedIcon />} disabled={busy === p.id || !canManage}
                        onClick={() => uninstall(p)}>{t('actions.uninstall')}</Button>
                    </span>
                  </Tooltip>
                </CardContent>
              </Card>
            ))}
          </Stack>
        )}
      </Box>

      {logsFor && (
        <PluginLogDialog
          open={!!logsFor}
          pluginId={logsFor.id}
          pluginName={logsFor.name}
          onClose={() => setLogsFor(null)}
        />
      )}

      {settingsFor && (
        <PluginSettingsDialog
          open={!!settingsFor}
          pluginId={settingsFor.id}
          pluginName={settingsFor.name}
          onClose={() => { setSettingsFor(null); load(); }}
        />
      )}
    </Container>
  );
}
