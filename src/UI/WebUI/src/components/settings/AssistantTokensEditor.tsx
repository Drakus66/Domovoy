// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

import { useCallback, useEffect, useMemo, useState } from 'react';
import { useTranslation } from 'react-i18next';
import {
  Alert, Box, Button, Chip, Dialog, DialogActions, DialogContent, DialogTitle, FormControlLabel,
  IconButton, LinearProgress, MenuItem, Stack, Switch, TextField, Tooltip, Typography,
} from '@mui/material';
import AddRoundedIcon from '@mui/icons-material/AddRounded';
import ContentCopyRoundedIcon from '@mui/icons-material/ContentCopyRounded';
import KeyOffRoundedIcon from '@mui/icons-material/KeyOffRounded';
import {
  assistantApi, AssistantToken, AssistantTokenCreated, MCP_PATH, RiskClass,
} from '../../api/assistant';
import { securityApi, User } from '../../api/security';
import { fmtDateTime } from '../../i18n/format';
import { confirmAction } from '../../store/confirmStore';

const GUEST = 'guest';
const RISKS: RiskClass[] = ['free', 'confirm', 'owner'];

interface Draft {
  name: string;
  actsAs: string;
  readOnly: boolean;
  maxRisk: RiskClass;
}

const EMPTY: Draft = { name: '', actsAs: GUEST, readOnly: true, maxRisk: 'confirm' };

const statusOf = (e: unknown): number | undefined =>
  (e as { response?: { status?: number } })?.response?.status;

const serverError = (e: unknown): string | undefined =>
  (e as { response?: { data?: { error?: string } } })?.response?.data?.error;

/** Copies text, quietly doing nothing where the clipboard is unavailable (plain http on a LAN address). */
function CopyButton({ text, label }: { text: string; label: string }) {
  return (
    <Tooltip title={label}>
      <IconButton size="small" aria-label={label} onClick={() => { void navigator.clipboard?.writeText(text); }}>
        <ContentCopyRoundedIcon fontSize="small" />
      </IconButton>
    </Tooltip>
  );
}

/**
 * Assistant section of the settings page (assistant phase 1): where an MCP client application connects
 * (the MCP address) and the tokens it connects with. A token acts on behalf of a person or a guest and can
 * only narrow that principal's rights; the secret is shown once, right after it is issued.
 */
export default function AssistantTokensEditor() {
  const { t } = useTranslation('settings');
  const [tokens, setTokens] = useState<AssistantToken[] | null>(null);
  const [users, setUsers] = useState<User[]>([]);
  const [error, setError] = useState<string | null>(null);
  const [draft, setDraft] = useState<Draft | null>(null);
  const [busy, setBusy] = useState(false);
  const [created, setCreated] = useState<AssistantTokenCreated | null>(null);

  const address = `${window.location.origin}${MCP_PATH}`;

  const load = useCallback(async () => {
    try {
      setTokens(await assistantApi.listTokens());
      setError(null);
    } catch (e) {
      setTokens([]);
      setError(statusOf(e) === 403 ? t('assistant.errors.forbidden') : t('assistant.errors.load'));
    }
  }, [t]);

  useEffect(() => {
    void load();
    securityApi.getUsers().then(setUsers).catch(() => setUsers([]));
  }, [load]);

  const userName = useMemo(() => new Map(users.map((u) => [u.id, u.displayName])), [users]);
  const principal = (actsAs: string) =>
    actsAs === GUEST ? t('assistant.guest') : userName.get(actsAs) ?? actsAs;

  const issue = async () => {
    if (!draft || !draft.name.trim()) return;
    setBusy(true);
    try {
      const result = await assistantApi.createToken({
        name: draft.name.trim(),
        actsAs: draft.actsAs,
        readOnly: draft.readOnly,
        maxRisk: draft.actsAs === GUEST ? 'free' : draft.maxRisk,
      });
      setDraft(null);
      setCreated(result);
      await load();
    } catch (e) {
      setError(serverError(e) ?? (statusOf(e) === 403 ? t('assistant.errors.forbidden') : t('assistant.errors.create')));
    } finally {
      setBusy(false);
    }
  };

  const revoke = async (token: AssistantToken) => {
    if (!await confirmAction({ message: t('assistant.revokeConfirm', { name: token.name }) })) return;
    try {
      await assistantApi.revokeToken(token.id);
      await load();
    } catch {
      setError(t('assistant.errors.revoke'));
    }
  };

  const guestDraft = draft?.actsAs === GUEST;

  return (
    <Stack spacing={2}>
      <Box>
        <Typography variant="body2" fontWeight={600}>{t('assistant.address')}</Typography>
        <Stack direction="row" spacing={0.5} alignItems="center">
          <Typography variant="body2" sx={{ fontFamily: 'monospace', wordBreak: 'break-all' }}>{address}</Typography>
          <CopyButton text={address} label={t('assistant.copy')} />
        </Stack>
        <Typography variant="caption" color="text.secondary">{t('assistant.addressHint')}</Typography>
      </Box>

      {tokens === null && <LinearProgress sx={{ borderRadius: 1 }} />}
      {error && <Alert severity="warning" onClose={() => setError(null)}>{error}</Alert>}

      {tokens !== null && tokens.length === 0 && !error && (
        <Typography variant="body2" color="text.secondary">{t('assistant.empty')}</Typography>
      )}

      {tokens !== null && tokens.length > 0 && (
        <Stack spacing={1}>
          {tokens.map((tk) => {
            const revoked = !!tk.revokedAt;
            return (
              <Box
                key={tk.id}
                sx={{ border: 1, borderColor: 'divider', borderRadius: 1, px: 1.5, py: 1, opacity: revoked ? 0.6 : 1 }}
              >
                <Stack direction="row" spacing={1} alignItems="center" flexWrap="wrap" useFlexGap>
                  <Typography fontWeight={700}>{tk.name}</Typography>
                  <Chip size="small" variant="outlined" label={principal(tk.actsAs)} />
                  <Chip
                    size="small"
                    variant="outlined"
                    color={tk.readOnly ? 'default' : 'primary'}
                    label={tk.readOnly ? t('assistant.readOnlyChip') : t('assistant.control')}
                  />
                  {!tk.readOnly && (
                    <Chip size="small" variant="outlined" label={t(`assistant.risk.${tk.maxRisk}`, { defaultValue: tk.maxRisk })} />
                  )}
                  {revoked && <Chip size="small" color="warning" label={t('assistant.revoked')} />}
                  <Box flex={1} />
                  {!revoked && (
                    <Tooltip title={t('assistant.revoke')}>
                      <IconButton size="small" aria-label={t('assistant.revoke')} onClick={() => revoke(tk)}>
                        <KeyOffRoundedIcon fontSize="small" />
                      </IconButton>
                    </Tooltip>
                  )}
                </Stack>
                <Typography variant="caption" color="text.secondary">
                  {t('assistant.created', { when: fmtDateTime(tk.createdAt) })}
                  {' · '}
                  {tk.lastUsedAt ? t('assistant.lastUsed', { when: fmtDateTime(tk.lastUsedAt) }) : t('assistant.neverUsed')}
                </Typography>
              </Box>
            );
          })}
        </Stack>
      )}

      <Box>
        <Button startIcon={<AddRoundedIcon />} variant="outlined" onClick={() => setDraft({ ...EMPTY })}>
          {t('assistant.create')}
        </Button>
      </Box>

      <Dialog open={draft !== null} onClose={() => !busy && setDraft(null)} fullWidth maxWidth="sm">
        <DialogTitle>{t('assistant.create')}</DialogTitle>
        <DialogContent>
          {draft && (
            <Stack spacing={2} mt={1}>
              <TextField
                label={t('assistant.name')} placeholder={t('assistant.namePlaceholder')} value={draft.name}
                autoFocus required fullWidth inputProps={{ maxLength: 80 }}
                onChange={(e) => setDraft({ ...draft, name: e.target.value })}
              />
              <TextField
                select label={t('assistant.actsAs')} value={draft.actsAs} fullWidth
                onChange={(e) => setDraft({ ...draft, actsAs: e.target.value })}
              >
                <MenuItem value={GUEST}>{t('assistant.guest')}</MenuItem>
                {users.filter((u) => u.enabled !== false).map((u) => (
                  <MenuItem key={u.id} value={u.id}>{u.displayName}</MenuItem>
                ))}
              </TextField>
              {guestDraft && <Alert severity="info">{t('assistant.guestHint')}</Alert>}
              <FormControlLabel
                control={<Switch checked={draft.readOnly} onChange={(e) => setDraft({ ...draft, readOnly: e.target.checked })} />}
                label={(
                  <Box>
                    <Typography variant="body2">{t('assistant.readOnly')}</Typography>
                    <Typography variant="caption" color="text.secondary">{t('assistant.readOnlyHint')}</Typography>
                  </Box>
                )}
              />
              {!draft.readOnly && !guestDraft && (
                <TextField
                  select label={t('assistant.maxRisk')} value={draft.maxRisk} fullWidth
                  helperText={t(`assistant.riskHint.${draft.maxRisk}`)}
                  onChange={(e) => setDraft({ ...draft, maxRisk: e.target.value as RiskClass })}
                >
                  {RISKS.map((r) => <MenuItem key={r} value={r}>{t(`assistant.risk.${r}`)}</MenuItem>)}
                </TextField>
              )}
            </Stack>
          )}
        </DialogContent>
        <DialogActions>
          <Button onClick={() => setDraft(null)} disabled={busy}>{t('assistant.cancel')}</Button>
          <Button variant="contained" onClick={issue} disabled={busy || !draft?.name.trim()}>{t('assistant.issue')}</Button>
        </DialogActions>
      </Dialog>

      <Dialog open={created !== null} onClose={() => setCreated(null)} fullWidth maxWidth="sm">
        <DialogTitle>{t('assistant.secretTitle')}</DialogTitle>
        <DialogContent>
          {created && (
            <Stack spacing={2} mt={1}>
              <Alert severity="warning">{t('assistant.secretWarning')}</Alert>
              <Stack direction="row" spacing={0.5} alignItems="center">
                <Typography
                  variant="body2"
                  data-testid="assistant-secret"
                  sx={{ fontFamily: 'monospace', wordBreak: 'break-all', flex: 1 }}
                >
                  {created.secret}
                </Typography>
                <CopyButton text={created.secret} label={t('assistant.copy')} />
              </Stack>
            </Stack>
          )}
        </DialogContent>
        <DialogActions>
          <Button variant="contained" onClick={() => setCreated(null)}>{t('assistant.close')}</Button>
        </DialogActions>
      </Dialog>
    </Stack>
  );
}
