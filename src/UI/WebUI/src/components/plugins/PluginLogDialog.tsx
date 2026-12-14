// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

import { useCallback, useEffect, useRef, useState } from 'react';
import { useTranslation } from 'react-i18next';
import {
  Alert, Box, Button, Chip, Dialog, DialogActions, DialogContent, DialogTitle, LinearProgress, Stack,
  Typography,
} from '@mui/material';
import { pluginsApi, PluginLogRecord } from '../../api/plugins';
import { fmtTime } from '../../i18n/format';

/** How many records the dialog keeps — the same as the supervisor's buffer, so nothing is lost by trimming. */
const KEEP = 500;
const POLL_MS = 2000;

const LEVEL: Record<string, { label: string; color: 'default' | 'info' | 'warning' | 'error' }> = {
  Verbose: { label: 'VRB', color: 'default' },
  Debug: { label: 'DBG', color: 'default' },
  Information: { label: 'INF', color: 'info' },
  Warning: { label: 'WRN', color: 'warning' },
  Error: { label: 'ERR', color: 'error' },
  Fatal: { label: 'FTL', color: 'error' },
};

/**
 * A plugin's own output (plan «логи плагинов» Л1): the supervisor captures stdout/stderr and keeps the last
 * records in memory, so this works even when the journal's database or the bus is down — exactly when a plugin
 * that dies on start needs explaining. Polls for news while open and follows the tail unless scrolled up.
 */
export default function PluginLogDialog({
  pluginId, pluginName, open, onClose,
}: {
  pluginId: string;
  pluginName: string;
  open: boolean;
  onClose: () => void;
}) {
  const { t } = useTranslation('plugins');
  const [records, setRecords] = useState<PluginLogRecord[]>([]);
  const [loading, setLoading] = useState(true);
  const [error, setError] = useState<string | null>(null);
  const lastSeq = useRef(0);
  const epoch = useRef<string | undefined>(undefined);
  /** Bumped on each opening: an answer to a request from an earlier one is dropped. */
  const session = useRef(0);
  const inFlight = useRef(false);
  const scroller = useRef<HTMLDivElement>(null);
  const followTail = useRef(true);

  const poll = useCallback(async () => {
    // One request at a time: overlapping polls (a slow answer) would share lastSeq and append the same records twice.
    if (inFlight.current) return;
    inFlight.current = true;
    const asked = session.current;
    try {
      const res = await pluginsApi.getLogs(pluginId, lastSeq.current);
      if (asked !== session.current) return;
      // A new buffer — the supervisor restarted or the plugin was reinstalled (it lives in memory, seqs start
      // again at 1): what came is counted from the old one, so start over. A seq going back says the same.
      const restarted = (res.epoch !== undefined && epoch.current !== undefined && res.epoch !== epoch.current)
        || res.lastSeq < lastSeq.current;
      epoch.current = res.epoch;
      if (restarted) {
        lastSeq.current = 0;
        setRecords([]);
        return;
      }
      if (res.records.length > 0) {
        lastSeq.current = res.records[res.records.length - 1].seq;
        setRecords((prev) => [...prev, ...res.records].slice(-KEEP));
      }
      setError(null);
    } catch {
      if (asked === session.current) setError(t('logs.loadError'));
    } finally {
      // An earlier opening's request must not free the slot of the current one's.
      if (asked === session.current) {
        inFlight.current = false;
        setLoading(false);
      }
    }
  }, [pluginId, t]);

  useEffect(() => {
    if (!open) return;
    session.current += 1;
    inFlight.current = false;
    lastSeq.current = 0;
    epoch.current = undefined;
    followTail.current = true;
    setRecords([]);
    setLoading(true);
    poll();
    const timer = setInterval(poll, POLL_MS);
    return () => clearInterval(timer);
  }, [open, poll]);

  useEffect(() => {
    const el = scroller.current;
    if (el && followTail.current) el.scrollTop = el.scrollHeight;
  }, [records]);

  const onScroll = () => {
    const el = scroller.current;
    if (el) followTail.current = el.scrollHeight - el.scrollTop - el.clientHeight < 24;
  };

  return (
    <Dialog open={open} onClose={onClose} fullWidth maxWidth="lg">
      <DialogTitle>{t('logs.title', { name: pluginName })}</DialogTitle>
      <DialogContent dividers sx={{ p: 0 }}>
        <Typography variant="caption" color="text.secondary" component="p" sx={{ px: 2, pt: 1 }}>
          {t('logs.hint', { id: pluginId })}
        </Typography>
        {loading && <LinearProgress sx={{ mx: 2, my: 1 }} />}
        {error && <Alert severity="warning" sx={{ mx: 2, my: 1 }}>{error}</Alert>}
        <Box
          ref={scroller}
          onScroll={onScroll}
          data-testid="plugin-log"
          sx={{ height: '60vh', overflowY: 'auto', px: 2, py: 1, fontFamily: 'monospace', fontSize: 13 }}
        >
          {!loading && records.length === 0 && !error && (
            <Typography color="text.secondary" sx={{ fontFamily: 'inherit', py: 2 }}>{t('logs.empty')}</Typography>
          )}
          {records.map((r) => {
            const level = LEVEL[r.level] ?? { label: r.level, color: 'default' as const };
            const fromSupervisor = r.stream === 'supervisor';
            return (
              <Box key={r.seq} sx={{ py: 0.25, color: fromSupervisor ? 'text.secondary' : undefined }}>
                <Stack direction="row" spacing={1} alignItems="baseline">
                  <Box component="span" sx={{ color: 'text.disabled', flexShrink: 0 }}>
                    {fmtTime(r.timestamp, { hour: '2-digit', minute: '2-digit', second: '2-digit' })}
                  </Box>
                  <Chip size="small" variant="outlined" color={level.color} label={level.label}
                    sx={{ height: 18, fontSize: 11, fontFamily: 'inherit', flexShrink: 0 }} />
                  {r.stream !== 'stdout' && (
                    <Chip size="small" label={t(`logs.stream.${r.stream}`, { defaultValue: r.stream })}
                      sx={{ height: 18, fontSize: 11, flexShrink: 0 }} />
                  )}
                  <Box component="span" sx={{ whiteSpace: 'pre-wrap', wordBreak: 'break-word', minWidth: 0 }}>
                    {r.category && (
                      <Box component="span" sx={{ color: 'text.disabled' }}>{r.category}: </Box>
                    )}
                    {r.message}
                  </Box>
                </Stack>
                {r.exception && (
                  <Box component="pre" sx={{
                    m: 0, ml: 4, mt: 0.25, color: 'error.light', whiteSpace: 'pre-wrap', wordBreak: 'break-word',
                    fontFamily: 'inherit', fontSize: 12, maxHeight: 240, overflowY: 'auto',
                  }}
                  >
                    {r.exception}
                  </Box>
                )}
              </Box>
            );
          })}
        </Box>
      </DialogContent>
      <DialogActions>
        <Button onClick={onClose}>{t('logs.close')}</Button>
      </DialogActions>
    </Dialog>
  );
}
