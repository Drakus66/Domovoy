// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

import { useCallback, useEffect, useMemo, useState } from 'react';
import { useTranslation } from 'react-i18next';
import i18n from 'i18next';
import {
  Container, Box, Typography, Stack, Button, IconButton, LinearProgress, Alert,
  Card, CardContent, Tooltip, Chip, Dialog, DialogTitle, DialogContent, DialogActions,
  TextField, MenuItem, Divider, ToggleButtonGroup, ToggleButton,
} from '@mui/material';
import AddRoundedIcon from '@mui/icons-material/AddRounded';
import DeleteOutlineRoundedIcon from '@mui/icons-material/DeleteOutlineRounded';
import EditOutlinedIcon from '@mui/icons-material/EditOutlined';
import AccountTreeRoundedIcon from '@mui/icons-material/AccountTreeRounded';
import ViewListRoundedIcon from '@mui/icons-material/ViewListRounded';
import PublishRoundedIcon from '@mui/icons-material/PublishRounded';
import CircleIcon from '@mui/icons-material/Circle';
import { blocksApi, BlockCatalogEntry, BlockStatus, ControlBlock, NewBlock, PortBinding } from '../api/blocks';
import { CapabilityDevice } from '../api/capabilityDevices';
import { proposalsApi } from '../api/proposals';
import { apiErrorMessage } from '../api/errors';
import { fmtDateTime, formatValue } from '../i18n/format';
import { useDeviceNames } from '../components/devices/useDeviceNames';
import { acquireHub } from '../components/devices/useDeviceCollection';
import { deviceLabel } from '../components/devices/deviceNaming';
import { useSubmit } from '../hooks/useSubmit';
import { optionNameLabel, optionValueLabel } from '../i18n/optionLabels';
import { blockInputDesc, blockOptionDesc, blockTypeDesc, blockTypeTitle, paramDesc, paramLabel } from '../i18n/blockLabels';
import BlockGraph from '../components/blocks/BlockGraph';
import AddBlockPicker from '../components/blocks/AddBlockPicker';
import { toNewBlock } from '../components/blocks/blockGraphModel';
import { useFocusParam, scrollIntoViewRef } from '../hooks/useFocusParam';
import { confirmAction } from '../store/confirmStore';

const stageName = (s: number) =>
  i18n.t(s >= 2 ? 'blocks:stageName.full' : s === 1 ? 'blocks:stageName.bounded' : 'blocks:stageName.shadow');

// Live health of a block, folded into a single chip (issue #3): is it actually ticking, idle, or errored?
type BlockHealth = { label: string; color: 'success' | 'warning' | 'error' | 'default'; hint: string };
const blockHealth = (block: ControlBlock, status: BlockStatus | undefined): BlockHealth => {
  if (!block.enabled) return { label: i18n.t('blocks:status.disabled'), color: 'default', hint: i18n.t('blocks:status.disabledHint') };
  if (!status) return { label: i18n.t('blocks:status.idle'), color: 'default', hint: i18n.t('blocks:status.unknownHint') };
  if (status.lastError) return { label: i18n.t('blocks:status.error'), color: 'error', hint: i18n.t('blocks:status.errorHint', { error: status.lastError }) };
  if (!status.lastTickAt) return { label: i18n.t('blocks:status.idle'), color: 'warning', hint: i18n.t('blocks:status.idleHint') };
  const ageMs = Date.now() - new Date(status.lastTickAt).getTime();
  if (ageMs > 60_000) return { label: i18n.t('blocks:status.stalled'), color: 'warning', hint: i18n.t('blocks:status.stalledHint') };
  return {
    label: i18n.t('blocks:status.running'), color: 'success',
    hint: i18n.t('blocks:status.runningHint', { when: fmtDateTime(status.lastTickAt), count: status.tickCount }),
  };
};

// The authority ladder phrased as trust in the house spirit (2B staging):
// it starts by watching, then acts carefully, then runs the loop on its own.
const stageHint = (s: number) =>
  i18n.t(s >= 2 ? 'blocks:stageHint.full' : s === 1 ? 'blocks:stageHint.bounded' : 'blocks:stageHint.shadow');

const fmt = (v: unknown): string =>
  formatValue(typeof v === 'number' ? Math.round(v * 100) / 100 : v);

interface BlockDraft {
  id?: string; // present ⇒ editing an existing block (issue #4)
  name: string;
  typeId: string;
  enabled: boolean;
  params: Record<string, number>;
  options: Record<string, string>; // Epic 2Q: non-numeric knobs (enum/bool/text)
  inputs: Record<string, PortBinding>;
  outputs: Record<string, PortBinding>;
}

export default function Blocks() {
  const { t } = useTranslation('blocks');
  const focusId = useFocusParam();
  const [blocks, setBlocks] = useState<ControlBlock[]>([]);
  const [catalog, setCatalog] = useState<BlockCatalogEntry[]>([]);
  // Устройства (в т.ч. виртуальные устройства блоков с их живым выходом) — общий ресурс приложения:
  // состояние приходит по SignalR, а не 5-секундным опросом всего реестра.
  const { devices, nameOf, sorted: sortedDevices } = useDeviceNames();
  const [statuses, setStatuses] = useState<BlockStatus[]>([]);
  const [loading, setLoading] = useState(true);
  const [error, setError] = useState<string | null>(null);
  const [info, setInfo] = useState<string | null>(null);
  const [draft, setDraft] = useState<BlockDraft | null>(null);
  const [pickerOpen, setPickerOpen] = useState(false); // categorized catalog picker (Epic 2Q)
  const [view, setView] = useState<'list' | 'graph'>('list');
  const submit = useSubmit();

  const load = useCallback(async () => {
    setError(null);
    try {
      const [b, c] = await Promise.all([blocksApi.getBlocks(), blocksApi.getCatalog()]);
      setBlocks(b);
      setCatalog(c);
    } catch (err) {
      setError(apiErrorMessage(err, i18n.t('blocks:errors.load')));
    } finally {
      setLoading(false);
    }
  }, []);

  useEffect(() => { load(); }, [load]);

  // Живой выход блоков приходит по общему хабу устройств.
  useEffect(() => acquireHub(), []);

  // Здоровье блоков (тикает/простаивает/ошибка) — свой лёгкий опрос; на скрытой вкладке не опрашиваем.
  useEffect(() => {
    const refresh = () => {
      if (document.hidden) return;
      blocksApi.getStatus().then(setStatuses).catch(() => undefined);
    };
    refresh();
    const timer = setInterval(refresh, 5000);
    return () => clearInterval(timer);
  }, []);

  const deviceById = useMemo(() => new Map(devices.map((d) => [d.id, d])), [devices]);
  const typeById = useMemo(() => new Map(catalog.map((t) => [t.typeId, t])), [catalog]);
  const statusById = useMemo(() => new Map(statuses.map((s) => [s.blockId, s])), [statuses]);

  const openDraft = (d: BlockDraft | null) => { submit.reset(); setDraft(d); };

  const startCreate = (entry: BlockCatalogEntry) => {
    openDraft({
      name: '',
      typeId: entry.typeId,
      enabled: true,
      params: Object.fromEntries(entry.params.map((p) => [p.name, p.default])),
      options: Object.fromEntries((entry.options ?? []).map((o) => [o.name, o.default])),
      inputs: Object.fromEntries(entry.inputs.map((p) => [p.name, { deviceId: '', capabilityId: '' }])),
      outputs: Object.fromEntries(entry.outputs.map((o) => [o.id, { deviceId: '', capabilityId: '' }])),
    });
  };

  // Open the same authoring dialog pre-filled with an existing block (issue #4). Every catalog port is
  // seeded so unbound ports still render; the block's saved bindings overwrite the ones it has.
  const startEdit = (b: ControlBlock) => {
    const entry = typeById.get(b.typeId);
    openDraft({
      id: b.id,
      name: b.name,
      typeId: b.typeId,
      enabled: b.enabled,
      params: { ...Object.fromEntries((entry?.params ?? []).map((p) => [p.name, p.default])), ...b.params },
      options: { ...Object.fromEntries((entry?.options ?? []).map((o) => [o.name, o.default])), ...(b.options ?? {}) },
      inputs: { ...Object.fromEntries((entry?.inputs ?? []).map((p) => [p.name, { deviceId: '', capabilityId: '' }])), ...b.inputs },
      outputs: { ...Object.fromEntries((entry?.outputs ?? []).map((o) => [o.id, { deviceId: '', capabilityId: '' }])), ...b.outputs },
    });
  };

  const save = async () => {
    if (!draft || !draft.name.trim()) return;
    // Drop unbound input/output ports (bindings are optional).
    const inputs = Object.fromEntries(
      Object.entries(draft.inputs).filter(([, b]) => b.deviceId && b.capabilityId),
    );
    const outputs = Object.fromEntries(
      Object.entries(draft.outputs).filter(([, b]) => b.deviceId && b.capabilityId),
    );
    const edited = {
      name: draft.name.trim(), typeId: draft.typeId, enabled: draft.enabled,
      params: draft.params, options: draft.options, inputs, outputs,
    };
    // Правка собирается поверх сохранённого блока: диалог не редактирует зону и раскладку на графе,
    // и прежний payload из одних полей диалога их стирал.
    const existing = draft.id ? blocks.find((b) => b.id === draft.id) : undefined;
    const payload: NewBlock = existing ? toNewBlock({ ...existing, ...edited }) : edited;
    const ok = await submit.run(async () => {
      if (draft.id) await blocksApi.updateBlock(draft.id, payload);
      else await blocksApi.createBlock(payload);
    }, t(draft.id ? 'errors.update' : 'errors.create'));
    if (!ok) return;
    setDraft(null);
    await load();
  };

  // Persist wiring/layout edited on the graph canvas (Epic 1E), then reload once so dirty state clears.
  const saveGraph = useCallback(async (changed: ControlBlock[]) => {
    setError(null);
    try {
      for (const b of changed) await blocksApi.updateBlock(b.id, toNewBlock(b));
      await load();
    } catch (err) {
      setError(apiErrorMessage(err, t('errors.update')));
    }
  }, [load, t]);

  const remove = async (b: ControlBlock) => {
    if (!await confirmAction({ message: t('confirmDelete', { name: b.name }) })) return;
    try { await blocksApi.deleteBlock(b.id); await load(); }
    catch (err) { setError(apiErrorMessage(err, t('errors.delete'))); }
  };

  // Promotion goes through the approval queue (Epic 2C), not a direct stage edit — a human approves the
  // Shadow → Bounded → Full step after reading the scorecard.
  const proposePromotion = async (b: ControlBlock) => {
    const current = Math.round(b.params.stage ?? 0);
    const next = Math.min(2, current + 1);
    setError(null); setInfo(null);
    try {
      await proposalsApi.create({
        kind: 'BlockPromotion',
        title: t('promote.title', { name: b.name, from: stageName(current), to: stageName(next) }),
        blockId: b.id,
        fromStage: current,
        toStage: next,
        source: 'user',
        rationale: t('promote.rationale'),
      });
      setInfo(t('promote.queued', { name: b.name }));
    } catch (err) {
      setError(apiErrorMessage(err, t('errors.promote')));
    }
  };

  return (
    <Container maxWidth="lg">
      <Box py={{ xs: 3, md: 4 }}>
        <Stack direction="row" alignItems="flex-start" justifyContent="space-between" mb={2.5} spacing={2} flexWrap="wrap" useFlexGap>
          <Box flex={1} minWidth={240}>
            <Typography variant="h4" component="h1" fontWeight={700}>{t('title')}</Typography>
            <Typography variant="caption" color="text.secondary">
              {t('subtitle')}
            </Typography>
          </Box>
          <Stack direction="row" spacing={1.5} alignItems="center" sx={{ flexShrink: 0, pt: 0.5 }}>
            <ToggleButtonGroup size="small" exclusive value={view} onChange={(_, v) => v && setView(v)}>
              <ToggleButton value="list"><ViewListRoundedIcon fontSize="small" sx={{ mr: 0.5 }} />{t('view.list')}</ToggleButton>
              <ToggleButton value="graph"><AccountTreeRoundedIcon fontSize="small" sx={{ mr: 0.5 }} />{t('view.graph')}</ToggleButton>
            </ToggleButtonGroup>
            {/* One entry point into the categorized catalog picker (Epic 2Q) — replaces the per-type chip wall. */}
            <Button variant="contained" startIcon={<AddRoundedIcon />} onClick={() => setPickerOpen(true)}>
              {t('addBlock')}
            </Button>
          </Stack>
        </Stack>

        {loading && <LinearProgress sx={{ mb: 2, borderRadius: 1 }} />}
        {error && <Alert severity="warning" sx={{ mb: 2 }} onClose={() => setError(null)}>{error}</Alert>}
        {info && <Alert severity="info" sx={{ mb: 2 }} onClose={() => setInfo(null)}>{info}</Alert>}

        {view === 'graph' ? (
          <BlockGraph blocks={blocks} devices={devices} catalog={catalog} onSave={saveGraph} />
        ) : blocks.length === 0 && !loading ? (
          <Box textAlign="center" py={8}>
            <AccountTreeRoundedIcon sx={{ fontSize: 64, color: 'text.disabled', mb: 2 }} />
            <Typography color="text.secondary">
              {t('empty')}
            </Typography>
          </Box>
        ) : (
          <Stack spacing={1.5}>
            {blocks.map((b) => {
              const type = typeById.get(b.typeId);
              const vdev = deviceById.get(b.deviceId);
              // ML governor blocks carry a `stage` param; below Full they can be promoted via the queue.
              const isGovernor = type?.params.some((p) => p.name === 'stage') ?? false;
              const stage = Math.round(b.params.stage ?? 0);
              const health = blockHealth(b, statusById.get(b.id));
              return (
                <Card key={b.id} variant="outlined" ref={scrollIntoViewRef(focusId === b.id)}
                  sx={focusId === b.id ? { borderColor: 'primary.main', boxShadow: 2 } : undefined}>
                  <CardContent sx={{ py: 1.5, '&:last-child': { pb: 1.5 } }}>
                    <Stack direction="row" alignItems="flex-start" spacing={2}>
                      <Box flex={1} minWidth={0}>
                        <Stack direction="row" spacing={1} alignItems="center" flexWrap="wrap" useFlexGap mb={0.5}>
                          <Typography fontWeight={700}>{b.name}</Typography>
                          <Chip size="small" variant="outlined" label={type ? blockTypeTitle(type.typeId, type.title) : b.typeId} />
                          <Tooltip title={health.hint}>
                            <Chip size="small" variant="outlined" color={health.color}
                              icon={<CircleIcon sx={{ fontSize: '0.7rem !important' }} />} label={health.label} />
                          </Tooltip>
                          {isGovernor && (
                            <Tooltip title={stageHint(stage)}>
                              <Chip size="small" variant="outlined" color={stage === 0 ? 'default' : 'primary'}
                                label={t('chip.stage', { stage: stageName(stage) })} />
                            </Tooltip>
                          )}
                        </Stack>

                        {Object.keys(b.inputs).length > 0 && (
                          <Typography variant="body2" color="text.secondary">
                            <b>{t('labels.inputs')}</b>{' '}
                            {Object.entries(b.inputs).map(([port, bind]) =>
                              `${port} ← ${nameOf(bind.deviceId)}.${bind.capabilityId}`).join(' · ')}
                          </Typography>
                        )}

                        <Typography variant="body2" color="text.secondary">
                          <b>{t('labels.output')}</b>{' '}
                          {vdev && vdev.state && Object.keys(vdev.state).length > 0
                            ? Object.entries(vdev.state).map(([k, v]) => `${k}=${fmt(v)}`).join(' · ')
                            : <em>{t('labels.noSamples')}</em>}
                        </Typography>
                        {Object.keys(b.outputs).length > 0 && (
                          <Typography variant="body2" color="text.secondary">
                            <b>{t('labels.drives')}</b>{' '}
                            {Object.entries(b.outputs).map(([cap, bind]) =>
                              `${cap} → ${nameOf(bind.deviceId)}.${bind.capabilityId}`).join(' · ')}
                          </Typography>
                        )}
                      </Box>
                      <Stack direction="row" spacing={0.5} alignItems="center" sx={{ flexShrink: 0 }}>
                        {isGovernor && stage < 2 && (
                          <Tooltip title={t('promote.tooltip')}>
                            <Button size="small" variant="outlined" startIcon={<PublishRoundedIcon />}
                              onClick={() => proposePromotion(b)}>
                              {t('promote.button')}
                            </Button>
                          </Tooltip>
                        )}
                        <Tooltip title={t('actions.edit')}>
                          <IconButton onClick={() => startEdit(b)}><EditOutlinedIcon /></IconButton>
                        </Tooltip>
                        <Tooltip title={t('actions.delete')}>
                          <IconButton onClick={() => remove(b)}><DeleteOutlineRoundedIcon /></IconButton>
                        </Tooltip>
                      </Stack>
                    </Stack>
                  </CardContent>
                </Card>
              );
            })}
          </Stack>
        )}
      </Box>

      <AddBlockPicker
        open={pickerOpen} catalog={catalog}
        onPick={(entry) => { setPickerOpen(false); startCreate(entry); }}
        onClose={() => setPickerOpen(false)}
      />

      <CreateDialog
        draft={draft} catalog={typeById} devices={sortedDevices}
        onChange={setDraft} onClose={() => openDraft(null)} onSave={save}
        busy={submit.busy} error={submit.error}
      />
    </Container>
  );
}

function CreateDialog({
  draft, catalog, devices, onChange, onClose, onSave, busy, error,
}: {
  draft: BlockDraft | null;
  catalog: Map<string, BlockCatalogEntry>;
  devices: CapabilityDevice[];
  onChange: (d: BlockDraft) => void;
  onClose: () => void;
  onSave: () => void;
  busy: boolean;
  error: string | null;
}) {
  const { t } = useTranslation('blocks');
  const type = draft ? catalog.get(draft.typeId) : undefined;
  const capsOf = (deviceId: string) => devices.find((d) => d.id === deviceId)?.capabilities ?? [];
  const isEdit = !!draft?.id;

  return (
    <Dialog open={draft !== null} onClose={onClose} fullWidth maxWidth="sm">
      <DialogTitle>
        {t(isEdit ? 'dialog.editTitle' : 'dialog.title', { type: type ? blockTypeTitle(type.typeId, type.title) : t('dialog.blockFallback') })}
      </DialogTitle>
      <DialogContent>
        {draft && type && (
          <Stack spacing={2.5} mt={1}>
            {error && <Alert severity="error">{error}</Alert>}
            <Typography variant="caption" color="text.secondary">{blockTypeDesc(type.typeId, type.description)}</Typography>
            <TextField label={t('dialog.name')} value={draft.name} autoFocus required fullWidth
              onChange={(e) => onChange({ ...draft, name: e.target.value })} />

            {type.inputs.length > 0 && (
              <Box>
                <Typography variant="overline" color="text.secondary">{t('dialog.inputsSection')}</Typography>
                {type.inputs.map((port) => {
                  const bind = draft.inputs[port.name] ?? { deviceId: '', capabilityId: '' };
                  return (
                    <Stack key={port.name} direction={{ xs: 'column', sm: 'row' }} spacing={1.5} mt={1}>
                      <TextField select label={t('dialog.deviceSuffix', { port: port.name })} value={bind.deviceId} fullWidth
                        helperText={blockInputDesc(draft.typeId, port.name, port.description)}
                        onChange={(e) => onChange({
                          ...draft,
                          inputs: { ...draft.inputs, [port.name]: { deviceId: e.target.value, capabilityId: '' } },
                        })}>
                        <MenuItem value=""><em>{t('dialog.none')}</em></MenuItem>
                        {devices.map((d) => <MenuItem key={d.id} value={d.id}>{deviceLabel(d)}</MenuItem>)}
                      </TextField>
                      <TextField select label={t('dialog.capability')} value={bind.capabilityId} fullWidth disabled={!bind.deviceId}
                        onChange={(e) => onChange({
                          ...draft,
                          inputs: { ...draft.inputs, [port.name]: { ...bind, capabilityId: e.target.value } },
                        })}>
                        {capsOf(bind.deviceId).map((c) => <MenuItem key={c.id} value={c.id}>{c.id}</MenuItem>)}
                      </TextField>
                    </Stack>
                  );
                })}
              </Box>
            )}

            {type.outputs.length > 0 && (
              <Box>
                <Typography variant="overline" color="text.secondary">{t('dialog.outputsSection')}</Typography>
                {type.outputs.map((out) => {
                  const bind = draft.outputs[out.id] ?? { deviceId: '', capabilityId: '' };
                  return (
                    <Stack key={out.id} direction={{ xs: 'column', sm: 'row' }} spacing={1.5} mt={1}>
                      <TextField select label={t('dialog.outputDeviceSuffix', { output: out.id })} value={bind.deviceId} fullWidth
                        helperText={t('dialog.outputHelper')}
                        onChange={(e) => onChange({
                          ...draft,
                          outputs: { ...draft.outputs, [out.id]: { deviceId: e.target.value, capabilityId: '' } },
                        })}>
                        <MenuItem value=""><em>{t('dialog.none')}</em></MenuItem>
                        {devices.map((d) => <MenuItem key={d.id} value={d.id}>{deviceLabel(d)}</MenuItem>)}
                      </TextField>
                      <TextField select label={t('dialog.capability')} value={bind.capabilityId} fullWidth disabled={!bind.deviceId}
                        onChange={(e) => onChange({
                          ...draft,
                          outputs: { ...draft.outputs, [out.id]: { ...bind, capabilityId: e.target.value } },
                        })}>
                        {capsOf(bind.deviceId).filter((c) => c.writable).map((c) => <MenuItem key={c.id} value={c.id}>{c.id}</MenuItem>)}
                      </TextField>
                    </Stack>
                  );
                })}
              </Box>
            )}

            {type.params.length > 0 && (
              <Box>
                <Typography variant="overline" color="text.secondary">{t('dialog.parametersSection')}</Typography>
                <Stack spacing={1.5} mt={1}>
                  {type.params.map((p) => (
                    p.name === 'stage' ? (
                      // ML authority stage (Epic 2B): a friendly selector over the numeric 0/1/2 param.
                      // Directly editable (Epic 2P decision №1): saving IS the human's explicit approval;
                      // the Promote button (approval queue, 2C) remains the system-initiated path.
                      <TextField
                        key={p.name} select label={t('dialog.authorityStage')}
                        value={draft.params[p.name] ?? p.default}
                        helperText={isEdit ? t('dialog.stageDirect') : paramDesc(draft.typeId, p)}
                        onChange={(e) => onChange({
                          ...draft, params: { ...draft.params, [p.name]: Number(e.target.value) },
                        })}
                      >
                        <MenuItem value={0}>{t('stageOption.shadow')}</MenuItem>
                        <MenuItem value={1}>{t('stageOption.bounded')}</MenuItem>
                        <MenuItem value={2}>{t('stageOption.full')}</MenuItem>
                      </TextField>
                    ) : p.name === 'mode' ? (
                      // Thermostat mode (numeric 0/1/2) shown as a readable selector instead of a bare number.
                      <TextField
                        key={p.name} select label={paramLabel(draft.typeId, p)}
                        value={draft.params[p.name] ?? p.default}
                        helperText={paramDesc(draft.typeId, p)}
                        onChange={(e) => onChange({
                          ...draft, params: { ...draft.params, [p.name]: Number(e.target.value) },
                        })}
                      >
                        <MenuItem value={0}>{t('modeOption.heat')}</MenuItem>
                        <MenuItem value={1}>{t('modeOption.cool')}</MenuItem>
                        <MenuItem value={2}>{t('modeOption.both')}</MenuItem>
                      </TextField>
                    ) : (
                      <TextField
                        key={p.name} type="number" label={paramLabel(draft.typeId, p)}
                        value={draft.params[p.name] ?? p.default}
                        helperText={paramDesc(draft.typeId, p)}
                        onChange={(e) => onChange({
                          ...draft, params: { ...draft.params, [p.name]: Number(e.target.value) },
                        })}
                      />
                    )
                  ))}
                </Stack>
              </Box>
            )}

            {(type.options?.length ?? 0) > 0 && (
              <Box>
                <Typography variant="overline" color="text.secondary">{t('dialog.optionsSection')}</Typography>
                <Stack spacing={1.5} mt={1}>
                  {type.options!.map((op) => {
                    const value = draft.options[op.name] ?? op.default;
                    const set = (v: string) => onChange({ ...draft, options: { ...draft.options, [op.name]: v } });
                    if (op.kind === 'Enum') {
                      return (
                        <TextField key={op.name} select label={optionNameLabel(t, op.name)} value={value}
                          helperText={blockOptionDesc(draft.typeId, op.name, op.description)}
                          onChange={(e) => set(e.target.value)}>
                          {(op.values ?? []).map((v) => <MenuItem key={v} value={v}>{optionValueLabel(t, v)}</MenuItem>)}
                        </TextField>
                      );
                    }
                    if (op.kind === 'Bool') {
                      return (
                        <TextField key={op.name} select label={optionNameLabel(t, op.name)} value={value}
                          helperText={blockOptionDesc(draft.typeId, op.name, op.description)}
                          onChange={(e) => set(e.target.value)}>
                          <MenuItem value="true">{t('dialog.yes')}</MenuItem>
                          <MenuItem value="false">{t('dialog.no')}</MenuItem>
                        </TextField>
                      );
                    }
                    // Text — a script (multiline monospace) or a free string.
                    const isScript = op.name === 'script';
                    return (
                      <TextField key={op.name} label={optionNameLabel(t, op.name)} value={value} fullWidth
                        helperText={blockOptionDesc(draft.typeId, op.name, op.description)}
                        multiline={isScript} minRows={isScript ? 4 : undefined}
                        InputProps={isScript ? { sx: { fontFamily: 'monospace', fontSize: 13 } } : undefined}
                        onChange={(e) => set(e.target.value)} />
                    );
                  })}
                </Stack>
              </Box>
            )}

            <Divider />
            <Typography variant="caption" color="text.secondary">
              {t('dialog.outputsSummary', {
                list: type.outputs.map((o) => `${o.id}${o.writable ? ` (${t('dialog.writable')})` : ''}`).join(', '),
              })}
            </Typography>
          </Stack>
        )}
      </DialogContent>
      <DialogActions>
        <Button onClick={onClose}>{t('actions.cancel')}</Button>
        <Button variant="contained" onClick={onSave} disabled={!draft?.name.trim() || busy}>
          {t(isEdit ? 'actions.save' : 'actions.create')}
        </Button>
      </DialogActions>
    </Dialog>
  );
}
