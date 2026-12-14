// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

import { useCallback, useEffect, useState } from 'react';
import { useTranslation } from 'react-i18next';
import {
  Alert, Box, Button, Chip, CircularProgress, Dialog, DialogActions, DialogContent, DialogTitle, IconButton,
  Menu, MenuItem, Stack, Table, TableBody, TableCell, TableHead, TableRow, TextField, Tooltip,
  Typography,
} from '@mui/material';
import AddRoundedIcon from '@mui/icons-material/AddRounded';
import MoreVertRoundedIcon from '@mui/icons-material/MoreVertRounded';
import {
  boardEndpoint, espHomeApi, ESPHOME_API_PORT, formatMac, type EspHomeApiBoard, type EspHomeApiKey,
  type EspHomeApiProbe,
} from '../../api/espHomeApi';
import { apiErrorMessage, httpStatus, isForbidden } from '../../api/errors';
import { confirmAction } from '../../store/confirmStore';
import { PERMISSIONS, useCan } from '../../store/permissions';
import CopyButton from '../common/CopyButton';

/** How often the list is re-read while the section is open: connecting and key hand-over take seconds. */
export const POLL_MS = 5_000;

type ChipColor = 'default' | 'success' | 'info' | 'warning' | 'error';

const STATE_COLOR: Record<string, ChipColor> = {
  connected: 'success',
  connecting: 'info',
  found: 'default',
  needs_key: 'warning',
  key_rejected: 'error',
  provisioning_closed: 'warning',
  unreachable: 'warning',
  not_supported: 'default',
  api_version_mismatch: 'error',
  wrong_board: 'error',
};

/** The board asks for the owner's key: its YAML holds one, or the key it was given did not fit. */
const wantsKey = (b: EspHomeApiBoard) =>
  b.state === 'needs_key' || b.state === 'key_rejected' || (!b.adopted && b.encryption === 'key_set' && !b.hasKey);

type AddressTarget = { kind: 'probe' } | { kind: 'board'; board: EspHomeApiBoard };

/**
 * ESPHome boards over their native API (ESP32 step 3): found boards, what each needs, and the owner's actions —
 * connect (a board without a key gets one from the house), enter the YAML key, disconnect, show the key, forget.
 * «Add by address» covers a network without mDNS (Docker Desktop, another subnet). Owner only (`system.admin`).
 */
export default function EspHomeApiBoardsCard() {
  const { t } = useTranslation('settings');
  const canManage = useCan(PERMISSIONS.systemAdmin);
  const [boards, setBoards] = useState<EspHomeApiBoard[] | null>(null);
  const [probes, setProbes] = useState<EspHomeApiProbe[]>([]);
  const [loadError, setLoadError] = useState<string | null>(null);
  const [actionError, setActionError] = useState<string | null>(null);
  const [busy, setBusy] = useState<string | null>(null);
  const [menu, setMenu] = useState<{ anchor: HTMLElement; board: EspHomeApiBoard } | null>(null);
  const [keyFor, setKeyFor] = useState<EspHomeApiBoard | null>(null);
  const [addressFor, setAddressFor] = useState<AddressTarget | null>(null);
  const [revealed, setRevealed] = useState<EspHomeApiKey | null>(null);

  const load = useCallback(async () => {
    try {
      const [b, p] = await Promise.all([espHomeApi.list(), espHomeApi.listProbes()]);
      setBoards(b);
      setProbes(p);
      setLoadError(null);
    } catch (e) {
      setLoadError(isForbidden(e) ? t('apiBoards.errors.forbidden') : apiErrorMessage(e, t('apiBoards.errors.load')));
    }
  }, [t]);

  useEffect(() => {
    if (!canManage) return undefined;
    void load();
    const timer = window.setInterval(() => { void load(); }, POLL_MS);
    return () => window.clearInterval(timer);
  }, [canManage, load]);

  if (!canManage) {
    return <Typography variant="body2" color="text.secondary">{t('apiBoards.ownerOnly')}</Typography>;
  }

  const run = async (id: string, action: () => Promise<unknown>, failure: string) => {
    setBusy(id);
    setActionError(null);
    try {
      await action();
      await load();
    } catch (e) {
      setActionError(apiErrorMessage(e, failure));
    } finally {
      setBusy(null);
    }
  };

  const connect = (b: EspHomeApiBoard) => run(b.mac, () => espHomeApi.connect(b.mac), t('apiBoards.errors.action'));
  const disconnect = (b: EspHomeApiBoard) =>
    run(b.mac, () => espHomeApi.disconnect(b.mac), t('apiBoards.errors.action'));

  const reveal = async (b: EspHomeApiBoard) => {
    if (!await confirmAction({
      title: t('apiBoards.reveal.title'),
      message: t('apiBoards.reveal.confirm', { name: boardName(b) }),
      confirmLabel: t('apiBoards.reveal.show'),
      destructive: false,
    })) return;
    await run(b.mac, async () => setRevealed(await espHomeApi.revealKey(b.mac)), t('apiBoards.errors.action'));
  };

  const forget = async (b: EspHomeApiBoard) => {
    const message = b.keySource === 'provisioned'
      ? t('apiBoards.forget.confirmProvisioned', { name: boardName(b) })
      : t('apiBoards.forget.confirm', { name: boardName(b) });
    if (!await confirmAction({ title: t('apiBoards.forget.title'), message, confirmLabel: t('apiBoards.actions.forget') })) {
      return;
    }
    await run(b.mac, () => espHomeApi.forget(b.mac), t('apiBoards.errors.action'));
  };

  const removeProbe = (p: EspHomeApiProbe) =>
    run(p.id, () => espHomeApi.deleteProbe(p.id), t('apiBoards.errors.action'));

  const boardName = (b: EspHomeApiBoard) => b.friendlyName || b.name || formatMac(b.mac);

  const primary = (b: EspHomeApiBoard) => {
    const disabled = busy === b.mac;
    if (wantsKey(b)) {
      return <Button size="small" variant="contained" disabled={disabled} onClick={() => setKeyFor(b)}>{t('apiBoards.actions.enterKey')}</Button>;
    }
    if (b.adopted) {
      return <Button size="small" disabled={disabled} onClick={() => void disconnect(b)}>{t('apiBoards.actions.disconnect')}</Button>;
    }
    if (b.encryption === 'none') return null;
    return <Button size="small" variant="contained" disabled={disabled} onClick={() => void connect(b)}>{t('apiBoards.actions.connect')}</Button>;
  };

  if (loadError && boards === null) {
    return (
      <Alert severity="error" action={<Button size="small" onClick={() => void load()}>{t('apiBoards.retry')}</Button>}>
        {loadError}
      </Alert>
    );
  }

  if (boards === null) return <CircularProgress size={20} />;

  return (
    <Box>
      {actionError && <Alert severity="error" sx={{ mb: 1 }} onClose={() => setActionError(null)}>{actionError}</Alert>}

      {boards.length === 0 && probes.length === 0 ? (
        <Typography variant="body2" color="text.secondary">{t('apiBoards.empty')}</Typography>
      ) : (
        <Box sx={{ overflowX: 'auto' }}>
          <Table size="small">
            <TableHead>
              <TableRow>
                <TableCell>{t('apiBoards.table.board')}</TableCell>
                <TableCell>{t('apiBoards.table.address')}</TableCell>
                <TableCell>{t('apiBoards.table.encryption')}</TableCell>
                <TableCell>{t('apiBoards.table.state')}</TableCell>
                <TableCell align="right">{t('apiBoards.table.actions')}</TableCell>
              </TableRow>
            </TableHead>
            <TableBody>
              {boards.map((b) => (
                <TableRow key={b.mac}>
                  <TableCell>
                    <Typography variant="body2">{boardName(b)}</Typography>
                    <Typography variant="caption" color="text.secondary" sx={{ fontFamily: 'monospace' }}>
                      {formatMac(b.mac)}
                    </Typography>
                  </TableCell>
                  <TableCell>
                    <Typography variant="body2" sx={{ fontFamily: 'monospace' }}>{boardEndpoint(b) ?? '—'}</Typography>
                    <Typography variant="caption" color="text.secondary">
                      {b.manualAddress
                        ? t('apiBoards.foundBy.owner')
                        : b.foundBy.map((f) => t(`apiBoards.foundBy.${f}`, { defaultValue: f })).join(', ')}
                    </Typography>
                  </TableCell>
                  <TableCell>{t(`apiBoards.encryption.${b.encryption}`, { defaultValue: b.encryption })}</TableCell>
                  <TableCell>
                    <Tooltip title={b.lastError ?? ''}>
                      <Chip
                        size="small"
                        color={STATE_COLOR[b.state] ?? 'default'}
                        label={t(`apiBoards.state.${b.state}`, { defaultValue: b.state })}
                      />
                    </Tooltip>
                    {(b.state !== 'connected' || !b.adopted) && (
                      <Typography variant="caption" color="text.secondary" display="block" sx={{ mt: 0.5, maxWidth: 320 }}>
                        {hint(b, t)}
                      </Typography>
                    )}
                  </TableCell>
                  <TableCell align="right" sx={{ whiteSpace: 'nowrap' }}>
                    {primary(b)}
                    <IconButton
                      size="small"
                      aria-label={t('apiBoards.actions.more', { name: boardName(b) })}
                      onClick={(e) => setMenu({ anchor: e.currentTarget, board: b })}
                    >
                      <MoreVertRoundedIcon fontSize="small" />
                    </IconButton>
                  </TableCell>
                </TableRow>
              ))}
              {probes.map((p) => (
                <TableRow key={p.id}>
                  <TableCell>
                    <Typography variant="body2" color="text.secondary">{t('apiBoards.probe.title')}</Typography>
                  </TableCell>
                  <TableCell>
                    <Typography variant="body2" sx={{ fontFamily: 'monospace' }}>
                      {p.port === ESPHOME_API_PORT ? p.address : `${p.address}:${p.port}`}
                    </Typography>
                  </TableCell>
                  <TableCell>—</TableCell>
                  <TableCell>
                    {p.lastError ? (
                      <>
                        <Chip size="small" color="warning" label={t('apiBoards.probe.failed')} />
                        <Typography variant="caption" color="text.secondary" display="block" sx={{ mt: 0.5, maxWidth: 320 }}>
                          {p.lastError}
                        </Typography>
                      </>
                    ) : (
                      <Chip size="small" color="info" label={t('apiBoards.probe.checking')} />
                    )}
                  </TableCell>
                  <TableCell align="right">
                    <Button size="small" disabled={busy === p.id} onClick={() => void removeProbe(p)}>
                      {t('apiBoards.probe.remove')}
                    </Button>
                  </TableCell>
                </TableRow>
              ))}
            </TableBody>
          </Table>
        </Box>
      )}

      <Stack direction="row" justifyContent="flex-end" mt={1}>
        <Button size="small" startIcon={<AddRoundedIcon />} onClick={() => setAddressFor({ kind: 'probe' })}>
          {t('apiBoards.actions.addByAddress')}
        </Button>
      </Stack>

      <Menu anchorEl={menu?.anchor} open={menu !== null} onClose={() => setMenu(null)}>
        {menu && [
          menu.board.adopted ? (
            <MenuItem key="toggle" onClick={() => { const b = menu.board; setMenu(null); void disconnect(b); }}>
              {t('apiBoards.actions.disconnect')}
            </MenuItem>
          ) : menu.board.encryption !== 'none' ? (
            <MenuItem key="toggle" onClick={() => { const b = menu.board; setMenu(null); void connect(b); }}>
              {t('apiBoards.actions.connect')}
            </MenuItem>
          ) : null,
          <MenuItem key="key" onClick={() => { setKeyFor(menu.board); setMenu(null); }}>
            {t('apiBoards.actions.enterKey')}
          </MenuItem>,
          <MenuItem key="address" onClick={() => { setAddressFor({ kind: 'board', board: menu.board }); setMenu(null); }}>
            {t('apiBoards.actions.address')}
          </MenuItem>,
          <MenuItem
            key="reveal"
            disabled={!menu.board.hasKey && !menu.board.hasPendingKey}
            onClick={() => { const b = menu.board; setMenu(null); void reveal(b); }}
          >
            {t('apiBoards.actions.showKey')}
          </MenuItem>,
          <MenuItem key="forget" sx={{ color: 'error.main' }} onClick={() => { const b = menu.board; setMenu(null); void forget(b); }}>
            {t('apiBoards.actions.forget')}
          </MenuItem>,
        ]}
      </Menu>

      {keyFor && (
        <KeyDialog
          board={keyFor}
          name={boardName(keyFor)}
          onClose={() => setKeyFor(null)}
          onSaved={() => { setKeyFor(null); void load(); }}
        />
      )}
      {addressFor && (
        <AddressDialog
          target={addressFor}
          onClose={() => setAddressFor(null)}
          onSaved={() => { setAddressFor(null); void load(); }}
        />
      )}
      {revealed && <RevealDialog keyView={revealed} onClose={() => setRevealed(null)} />}
    </Box>
  );
}

/** What the owner can do about a board that is not (yet) serving, in words. */
function hint(b: EspHomeApiBoard, t: (k: string, o?: Record<string, unknown>) => string): string {
  if (!b.adopted && b.state === 'found') {
    if (b.encryption === 'none') return t('apiBoards.hint.not_supported');
    if (b.encryption === 'key_set' && !b.hasKey) return t('apiBoards.hint.needs_key');
    return t('apiBoards.hint.found');
  }
  if (!b.adopted) return t('apiBoards.hint.disconnected');
  return t(`apiBoards.hint.${b.state}`, { defaultValue: '' });
}

function KeyDialog({ board, name, onClose, onSaved }: {
  board: EspHomeApiBoard; name: string; onClose: () => void; onSaved: () => void;
}) {
  const { t } = useTranslation('settings');
  const [key, setKey] = useState('');
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState<string | null>(null);

  const save = async () => {
    setBusy(true);
    setError(null);
    try {
      await espHomeApi.setKey(board.mac, key.trim());
      onSaved();
    } catch (e) {
      setError(httpStatus(e) === 400 ? t('apiBoards.key.invalid') : apiErrorMessage(e, t('apiBoards.errors.action')));
    } finally {
      setBusy(false);
    }
  };

  return (
    <Dialog open onClose={onClose} fullWidth maxWidth="sm">
      <DialogTitle>{t('apiBoards.key.title', { name })}</DialogTitle>
      <DialogContent>
        <Typography variant="body2" color="text.secondary" mb={2}>{t('apiBoards.key.hint')}</Typography>
        {error && <Alert severity="error" sx={{ mb: 2 }}>{error}</Alert>}
        <TextField
          autoFocus
          fullWidth
          label={t('apiBoards.key.label')}
          value={key}
          onChange={(e) => setKey(e.target.value)}
          inputProps={{ spellCheck: false, style: { fontFamily: 'monospace' } }}
        />
      </DialogContent>
      <DialogActions>
        <Button onClick={onClose}>{t('apiBoards.cancel')}</Button>
        <Button variant="contained" disabled={busy || key.trim() === ''} onClick={() => void save()}>
          {t('apiBoards.key.save')}
        </Button>
      </DialogActions>
    </Dialog>
  );
}

function AddressDialog({ target, onClose, onSaved }: {
  target: AddressTarget; onClose: () => void; onSaved: () => void;
}) {
  const { t } = useTranslation('settings');
  const board = target.kind === 'board' ? target.board : null;
  const [address, setAddress] = useState(board?.manualAddress ?? '');
  const [port, setPort] = useState(String(board?.manualPort ?? ESPHOME_API_PORT));
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState<string | null>(null);

  const portNumber = port.trim() === '' ? null : Number(port);
  const portValid = portNumber === null || (Number.isInteger(portNumber) && portNumber >= 1 && portNumber <= 65535);
  const host = address.trim();

  const save = async () => {
    setBusy(true);
    setError(null);
    try {
      if (board) await espHomeApi.setAddress(board.mac, host === '' ? null : host, host === '' ? null : portNumber);
      else await espHomeApi.addProbe(host, portNumber);
      onSaved();
    } catch (e) {
      setError(httpStatus(e) === 400 ? t('apiBoards.address.invalid') : apiErrorMessage(e, t('apiBoards.errors.action')));
    } finally {
      setBusy(false);
    }
  };

  return (
    <Dialog open onClose={onClose} fullWidth maxWidth="xs">
      <DialogTitle>{board ? t('apiBoards.address.titleBoard') : t('apiBoards.address.titleProbe')}</DialogTitle>
      <DialogContent>
        <Typography variant="body2" color="text.secondary" mb={2}>
          {board ? t('apiBoards.address.hintBoard') : t('apiBoards.address.hintProbe')}
        </Typography>
        {error && <Alert severity="error" sx={{ mb: 2 }}>{error}</Alert>}
        <Stack direction="row" spacing={1} mt={1}>
          <TextField
            autoFocus
            fullWidth
            label={t('apiBoards.address.host')}
            placeholder="192.168.1.50"
            value={address}
            onChange={(e) => setAddress(e.target.value)}
            inputProps={{ spellCheck: false }}
          />
          <TextField
            label={t('apiBoards.address.port')}
            value={port}
            error={!portValid}
            onChange={(e) => setPort(e.target.value.replace(/[^\d]/g, ''))}
            sx={{ width: 110 }}
            inputProps={{ inputMode: 'numeric' }}
          />
        </Stack>
      </DialogContent>
      <DialogActions>
        <Button onClick={onClose}>{t('apiBoards.cancel')}</Button>
        <Button
          variant="contained"
          disabled={busy || !portValid || (!board && host === '')}
          onClick={() => void save()}
        >
          {board ? t('apiBoards.address.save') : t('apiBoards.address.check')}
        </Button>
      </DialogActions>
    </Dialog>
  );
}

function RevealDialog({ keyView, onClose }: { keyView: EspHomeApiKey; onClose: () => void }) {
  const { t } = useTranslation('settings');
  const key = keyView.key ?? keyView.pendingKey ?? '';
  const yaml = `api:\n  encryption:\n    key: "${key}"`;
  return (
    <Dialog open onClose={onClose} fullWidth maxWidth="sm">
      <DialogTitle>{t('apiBoards.reveal.title')}</DialogTitle>
      <DialogContent>
        {!keyView.key && keyView.pendingKey && (
          <Alert severity="info" sx={{ mb: 2 }}>{t('apiBoards.reveal.pending')}</Alert>
        )}
        <Stack direction="row" alignItems="center" spacing={1}>
          <Typography sx={{ fontFamily: 'monospace', wordBreak: 'break-all' }}>{key}</Typography>
          <CopyButton text={key} label={t('apiBoards.reveal.copy')} />
        </Stack>
        <Typography variant="body2" color="text.secondary" mt={2} mb={1}>{t('apiBoards.reveal.yaml')}</Typography>
        <Box component="pre" sx={{ m: 0, p: 1.5, bgcolor: 'action.hover', borderRadius: 1, fontSize: 13, overflowX: 'auto' }}>
          {yaml}
        </Box>
      </DialogContent>
      <DialogActions>
        <Button onClick={onClose}>{t('apiBoards.close')}</Button>
      </DialogActions>
    </Dialog>
  );
}
