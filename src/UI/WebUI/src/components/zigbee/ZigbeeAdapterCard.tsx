// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

import { useState } from 'react';
import { useTranslation } from 'react-i18next';
import {
  Alert, Box, Button, Chip, CircularProgress, Collapse, Dialog, DialogActions, DialogContent, DialogTitle,
  MenuItem, Stack, TextField, Typography,
} from '@mui/material';
import CheckCircleRoundedIcon from '@mui/icons-material/CheckCircleRounded';
import UsbRoundedIcon from '@mui/icons-material/UsbRounded';
import UsbOffRoundedIcon from '@mui/icons-material/UsbOffRounded';
import LanRoundedIcon from '@mui/icons-material/LanRounded';
import {
  DEFAULT_TCP_PORT, SelectAdapterRequest, ZIGBEE_ADAPTER_TYPES, ZigbeeAdapterCandidate, ZigbeeAdapterState,
  ZigbeeAdapterType, zigbeeAdapterApi,
} from '../../api/zigbee';
import { apiErrorMessage } from '../../api/errors';
import { zigbeeAdapter } from '../../store/liveData';
import { useAuthStore } from '../../store/authStore';

const SYSTEM_ADMIN = 'system.admin';

const isAdapterType = (v: string | null | undefined): v is ZigbeeAdapterType =>
  !!v && (ZIGBEE_ADAPTER_TYPES as readonly string[]).includes(v);

/**
 * Координатор Zigbee (стик plug-and-play): что воткнуто, что выбрано, что с Zigbee2MQTT. Здесь же владелец
 * подтверждает стик на общем USB-UART чипе, выбирает тип адаптера, забывает стик и указывает сетевой
 * координатор. Состояние — общий ресурс (опрос + SignalR), поэтому карточка на странице «Zigbee» и в настройках
 * показывает одно и то же.
 */
export default function ZigbeeAdapterCard() {
  const { t } = useTranslation('zigbee');
  const isOwner = useAuthStore((s) => s.hasPermission(SYSTEM_ADMIN));
  const { data: adapter, loading } = zigbeeAdapter.use();
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState<string | null>(null);
  const [tcpOpen, setTcpOpen] = useState(false);

  const run = async (action: () => Promise<ZigbeeAdapterState>) => {
    setBusy(true);
    setError(null);
    try {
      const next = await action();
      zigbeeAdapter.set(() => next);
    } catch (err) {
      // Отказ запускателя несёт причину (например, «нужен тип адаптера») — показать её, а не общий текст.
      const reason = (err as { response?: { data?: { error?: unknown } } })?.response?.data?.error;
      setError(typeof reason === 'string'
        ? t('adapter.actionErrorWith', { reason })
        : apiErrorMessage(err, t('adapter.actionError')));
    } finally {
      setBusy(false);
    }
  };

  if (loading && !adapter) {
    return (
      <Stack direction="row" spacing={1} alignItems="center">
        <CircularProgress size={16} />
        <Typography variant="body2" color="text.secondary">{t('adapter.checking')}</Typography>
      </Stack>
    );
  }

  if (!adapter || adapter.state === 'unavailable') {
    return <Alert severity="info">{t('adapter.unavailable')}</Alert>;
  }

  const select = (req: SelectAdapterRequest) => run(() => zigbeeAdapterApi.select(req));
  const forget = () => run(() => zigbeeAdapterApi.forget());
  const restart = () => run(() => zigbeeAdapterApi.restart());

  const showCandidates = adapter.state === 'candidate' || adapter.state === 'failed'
    || (adapter.state === 'absent' && adapter.candidates.length > 0);

  return (
    <Box>
      <AdapterStatus adapter={adapter} />

      {error && <Alert severity="error" sx={{ mt: 1.5 }} onClose={() => setError(null)}>{error}</Alert>}

      {showCandidates && (
        <CandidateList
          adapter={adapter}
          disabled={!isOwner || busy}
          onUse={(c, type) => select({ kind: 'usb', ident: c.ident, ...(type ? { adapter: type } : {}) })}
        />
      )}

      {isOwner && (
        <Stack direction="row" spacing={1} mt={2} flexWrap="wrap" useFlexGap>
          {(adapter.state === 'failed' || adapter.state === 'running') && (
            <Button size="small" variant="outlined" onClick={restart} disabled={busy}>{t('adapter.restart')}</Button>
          )}
          {adapter.selected && (
            <Button size="small" color="inherit" onClick={forget} disabled={busy}>{t('adapter.forget')}</Button>
          )}
          <Button size="small" startIcon={<LanRoundedIcon />} onClick={() => setTcpOpen(true)} disabled={busy}>
            {t('adapter.network.open')}
          </Button>
          {busy && <CircularProgress size={18} sx={{ alignSelf: 'center' }} />}
        </Stack>
      )}
      {!isOwner && adapter.state === 'candidate' && (
        <Typography variant="caption" color="text.secondary" display="block" mt={1}>{t('adapter.ownerOnly')}</Typography>
      )}

      <NetworkCoordinatorDialog
        open={tcpOpen}
        suggested={adapter.configAdapter}
        onClose={() => setTcpOpen(false)}
        onSubmit={(req) => { setTcpOpen(false); void select(req); }}
      />
    </Box>
  );
}

function AdapterStatus({ adapter }: { adapter: ZigbeeAdapterState }) {
  const { t } = useTranslation('zigbee');
  const sel = adapter.selected;
  const label = sel?.label ?? sel?.address ?? '—';
  const adapterType = sel?.adapter ? t(`adapter.types.${sel.adapter}`, { defaultValue: sel.adapter }) : null;

  switch (adapter.state) {
    case 'running':
      return (
        <Stack direction="row" spacing={1.5} alignItems="center">
          <CheckCircleRoundedIcon color="success" />
          <Box>
            <Typography variant="body2" fontWeight={600}>{t('adapter.running', { label })}</Typography>
            <Typography variant="caption" color="text.secondary">
              {[adapter.port, adapterType].filter(Boolean).join(' · ')}
            </Typography>
          </Box>
        </Stack>
      );
    case 'starting':
      return (
        <Stack direction="row" spacing={1.5} alignItems="center">
          <CircularProgress size={20} />
          <Typography variant="body2">{t('adapter.starting', { label, port: adapter.port ?? '' })}</Typography>
        </Stack>
      );
    case 'failed':
      return (
        <Alert severity="error">
          <Typography variant="body2" fontWeight={600}>{t('adapter.failed', { label })}</Typography>
          {adapter.error && (
            <Box component="pre" sx={{ m: 0, mt: 1, whiteSpace: 'pre-wrap', fontSize: 12, fontFamily: 'monospace' }}>
              {adapter.error}
            </Box>
          )}
          {adapter.retryAt && (
            <Typography variant="caption" display="block" mt={1}>
              {t('adapter.retryAt', { time: new Date(adapter.retryAt).toLocaleTimeString() })}
            </Typography>
          )}
          <Typography variant="caption" display="block" mt={0.5}>{t('adapter.failedHint')}</Typography>
        </Alert>
      );
    case 'candidate':
      return (
        <Alert severity={adapter.reason === 'other-adapter' ? 'warning' : 'info'} icon={<UsbRoundedIcon />}>
          {t(`adapter.candidate.${adapter.reason ?? 'confirm'}`, { label })}
        </Alert>
      );
    case 'absent':
    default:
      return sel
        ? (
          <Alert severity="warning" icon={<UsbOffRoundedIcon />}>
            {t('adapter.unplugged', { label })}
          </Alert>
        )
        : <Alert severity="info" icon={<UsbRoundedIcon />}>{t('adapter.absent')}</Alert>;
  }
}

function CandidateList({
  adapter, disabled, onUse,
}: {
  adapter: ZigbeeAdapterState;
  disabled: boolean;
  onUse: (candidate: ZigbeeAdapterCandidate, type: ZigbeeAdapterType | undefined) => void;
}) {
  const { t } = useTranslation('zigbee');
  const [showAll, setShowAll] = useState(false);
  const main = adapter.candidates.filter((c) => c.match !== 'unknown');
  const other = adapter.candidates.filter((c) => c.match === 'unknown');
  if (main.length === 0 && other.length === 0) return null;

  return (
    <Box mt={2}>
      <Typography variant="subtitle2" mb={1}>{t('adapter.candidates.title')}</Typography>
      <Stack spacing={1}>
        {main.map((c) => (
          <CandidateRow key={c.ident} candidate={c} adapter={adapter} disabled={disabled} onUse={onUse} />
        ))}
        {main.length === 0 && (
          <Typography variant="body2" color="text.secondary">{t('adapter.candidates.none')}</Typography>
        )}
      </Stack>
      {other.length > 0 && (
        <>
          <Button size="small" sx={{ mt: 1 }} onClick={() => setShowAll((v) => !v)}>
            {showAll ? t('adapter.candidates.hideOther') : t('adapter.candidates.showOther', { count: other.length })}
          </Button>
          <Collapse in={showAll}>
            <Stack spacing={1} mt={1}>
              {other.map((c) => (
                <CandidateRow key={c.ident} candidate={c} adapter={adapter} disabled={disabled} onUse={onUse} />
              ))}
            </Stack>
          </Collapse>
        </>
      )}
    </Box>
  );
}

function CandidateRow({
  candidate, adapter, disabled, onUse,
}: {
  candidate: ZigbeeAdapterCandidate;
  adapter: ZigbeeAdapterState;
  disabled: boolean;
  onUse: (candidate: ZigbeeAdapterCandidate, type: ZigbeeAdapterType | undefined) => void;
}) {
  const { t } = useTranslation('zigbee');
  const known = isAdapterType(candidate.adapter) ? candidate.adapter : undefined;
  const suggested = known ?? (isAdapterType(adapter.configAdapter) ? adapter.configAdapter : '');
  const [type, setType] = useState<ZigbeeAdapterType | ''>(suggested);
  const chosen = adapter.selected?.ident === candidate.ident;
  const ids = candidate.vendorId && candidate.productId ? `${candidate.vendorId}:${candidate.productId}` : null;

  return (
    <Box
      sx={{
        p: 1.5, borderRadius: 2, border: 1, borderColor: 'divider',
        display: 'flex', gap: 1.5, alignItems: 'center', flexWrap: 'wrap',
      }}
    >
      <Box sx={{ flex: '1 1 220px', minWidth: 0 }}>
        <Stack direction="row" spacing={1} alignItems="center">
          <Typography variant="body2" fontWeight={600} noWrap>{candidate.label}</Typography>
          <Chip
            size="small"
            variant="outlined"
            color={candidate.match === 'known' ? 'success' : candidate.match === 'generic' ? 'warning' : 'default'}
            label={t(`adapter.match.${candidate.match}`)}
          />
        </Stack>
        <Typography variant="caption" color="text.secondary">
          {[candidate.device, candidate.manufacturer, ids].filter(Boolean).join(' · ')}
        </Typography>
      </Box>
      <TextField
        select
        size="small"
        label={t('adapter.type')}
        value={type}
        onChange={(e) => setType(e.target.value as ZigbeeAdapterType)}
        sx={{ minWidth: 200 }}
        disabled={disabled}
        helperText={known ? t('adapter.typeDetected') : undefined}
      >
        {ZIGBEE_ADAPTER_TYPES.map((a) => (
          <MenuItem key={a} value={a}>{t(`adapter.types.${a}`)}</MenuItem>
        ))}
      </TextField>
      <Button
        variant={chosen ? 'outlined' : 'contained'}
        size="small"
        disabled={disabled || !type}
        onClick={() => onUse(candidate, type || undefined)}
      >
        {chosen ? t('adapter.useAgain') : t('adapter.use')}
      </Button>
    </Box>
  );
}

function NetworkCoordinatorDialog({
  open, suggested, onClose, onSubmit,
}: {
  open: boolean;
  suggested: string | null;
  onClose: () => void;
  onSubmit: (req: SelectAdapterRequest) => void;
}) {
  const { t } = useTranslation('zigbee');
  const [host, setHost] = useState('');
  const [port, setPort] = useState(String(DEFAULT_TCP_PORT));
  const [type, setType] = useState<ZigbeeAdapterType | ''>(isAdapterType(suggested) ? suggested : '');
  const portNumber = Number(port);
  const valid = host.trim().length > 0 && Number.isInteger(portNumber) && portNumber > 0 && portNumber < 65536 && !!type;

  return (
    <Dialog open={open} onClose={onClose} maxWidth="xs" fullWidth>
      <DialogTitle>{t('adapter.network.title')}</DialogTitle>
      <DialogContent>
        <Typography variant="body2" color="text.secondary" mb={2}>{t('adapter.network.hint')}</Typography>
        <Stack spacing={2}>
          <TextField
            label={t('adapter.network.host')}
            placeholder="192.168.1.50"
            value={host}
            onChange={(e) => setHost(e.target.value)}
            autoFocus
            fullWidth
          />
          <TextField
            label={t('adapter.network.port')}
            value={port}
            onChange={(e) => setPort(e.target.value.replace(/\D/g, ''))}
            inputProps={{ inputMode: 'numeric' }}
            fullWidth
          />
          <TextField
            select
            label={t('adapter.type')}
            value={type}
            onChange={(e) => setType(e.target.value as ZigbeeAdapterType)}
            fullWidth
          >
            {ZIGBEE_ADAPTER_TYPES.map((a) => (
              <MenuItem key={a} value={a}>{t(`adapter.types.${a}`)}</MenuItem>
            ))}
          </TextField>
        </Stack>
      </DialogContent>
      <DialogActions>
        <Button onClick={onClose}>{t('adapter.network.cancel')}</Button>
        <Button
          variant="contained"
          disabled={!valid}
          onClick={() => type && onSubmit({ kind: 'tcp', host: host.trim(), port: portNumber, adapter: type })}
        >
          {t('adapter.network.connect')}
        </Button>
      </DialogActions>
    </Dialog>
  );
}
