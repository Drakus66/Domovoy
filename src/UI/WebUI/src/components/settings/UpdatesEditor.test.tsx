// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

import { describe, it, expect, vi, beforeEach } from 'vitest';
import { render, screen, waitFor, fireEvent, within } from '../../test/utils';
import UpdatesEditor from './UpdatesEditor';
import { AxiosError, AxiosHeaders } from 'axios';
import { updatesApi, UpdateRun } from '../../api/updates';
import { useConfirmStore } from '../../store/confirmStore';

// Разбор ответов 409 (updatesConflict, conflictPlan) — настоящий: подменяется только транспорт.
vi.mock('../../api/updates', async (importOriginal) => ({
  ...(await importOriginal<typeof import('../../api/updates')>()),
  updatesApi: {
    getSettings: vi.fn(),
    saveSettings: vi.fn(),
    components: vi.fn(),
    check: vi.fn(),
    plan: vi.fn(),
    apply: vi.fn(),
    status: vi.fn(),
    history: vi.fn(),
    rollback: vi.fn(),
  },
}));

const mocked = vi.mocked(updatesApi);

/** Ответ службы обновлений с кодом и телом — как его отдаёт axios. */
const httpError = (status: number, data: unknown) =>
  new AxiosError('fail', String(status), undefined, undefined, {
    status, statusText: '', data, headers: {}, config: { headers: new AxiosHeaders() },
  });

const okRun = (over: Partial<UpdateRun> = {}): UpdateRun => ({
  id: 'run-1', startedAt: '2026-11-01T10:00:00Z', finishedAt: '2026-11-01T10:05:00Z', status: 'ok',
  channel: 'release', error: null, steps: [], plan: [], backupFile: null, topologyFrom: null, topologyTo: null,
  envKeysAdded: [], ...over,
});

const settings = {
  id: 'current',
  channel: 'release' as const,
  checkEnabled: true,
  checkIntervalHours: 6,
  backupBeforeUpdate: true,
  lastCheckAt: null,
  lastCheckResult: null,
  updatedAt: '',
};

const components = [
  { name: 'db-gateway', installed: '1.0.10', digest: 'sha256:a', available: '1.0.10', hasUpdate: false, deps: null },
  { name: 'automation-service', installed: '1.0.10', digest: 'sha256:b', available: '1.0.11', hasUpdate: true, deps: null },
];

/**
 * Кнопка «Обновить» есть в каждой строке таблицы, но у актуальных компонентов она отключена —
 * берём единственную активную, а не первую попавшуюся.
 */
const rowUpdateButton = () =>
  screen.getAllByRole('button', { name: /^Обновить$/i })
    .find((b) => !(b as HTMLButtonElement).disabled) as HTMLElement;

describe('UpdatesEditor', () => {
  beforeEach(() => {
    vi.clearAllMocks();
    mocked.getSettings.mockResolvedValue(settings);
    mocked.components.mockResolvedValue({ channel: 'release', components });
    mocked.status.mockResolvedValue({ status: 'idle' });
    mocked.history.mockResolvedValue([]);
    mocked.saveSettings.mockResolvedValue(settings);
  });

  it('shows what is installed against what the channel offers', async () => {
    render(<UpdatesEditor />);
    await waitFor(() => expect(mocked.components).toHaveBeenCalled());

    expect(await screen.findByText('automation-service')).toBeInTheDocument();
    // Компонент с обновлением показывает доступную версию, актуальный — «актуально».
    expect(screen.getByText('1.0.11')).toBeInTheDocument();
    expect(screen.getByText(/актуально/i)).toBeInTheDocument();
  });

  it('shows the effective channel when the owner never picked one', async () => {
    // Канал в настройках не выбран — дом следует DOMOVOY_CHANNEL из .env, и это должно быть видно,
    // а не подменяться «Стабильным» по умолчанию.
    mocked.getSettings.mockResolvedValue({ ...settings, channel: null });
    mocked.components.mockResolvedValue({ channel: 'dev', components });

    render(<UpdatesEditor />);

    await waitFor(() => expect(screen.getByRole('radio', { name: 'Разработка' })).toBeChecked());
  });

  it('shows the pulled-in components and the reason before anything is applied', async () => {
    // Главная ценность диалога: «вместе с этим обновится вот это, потому что…» — до нажатия.
    mocked.plan.mockResolvedValue({
      channel: 'release',
      ok: true,
      refusal: null,
      conflict: [],
      empty: false,
      groups: [{
        atomic: false,
        members: [
          {
            component: 'db-gateway', container: 'db-gateway', from: '1.0.10', to: '1.0.12',
            reason: 'automation-service требует db-api ≥ 5',
          },
          {
            component: 'automation-service', container: 'automation-service', from: '1.0.10', to: '1.0.11',
            reason: 'запрошено обновление',
          },
        ],
      }],
    });

    render(<UpdatesEditor />);
    await screen.findByText('automation-service');

    fireEvent.click(rowUpdateButton());

    await waitFor(() => expect(mocked.plan).toHaveBeenCalled());
    expect(await screen.findByText(/automation-service требует db-api/i)).toBeInTheDocument();
    // Ничего не применилось от одного лишь открытия диалога.
    expect(mocked.apply).not.toHaveBeenCalled();
  });

  it('explains an atomic group instead of just listing it', async () => {
    mocked.plan.mockResolvedValue({
      channel: 'release',
      ok: true,
      refusal: null,
      conflict: [],
      empty: false,
      groups: [{
        atomic: true,
        members: [
          { component: 'api-gateway', container: 'api-gateway', from: '1.0', to: '2.0', reason: 'взаимная зависимость' },
          { component: 'automation-service', container: 'automation-service', from: '1.0', to: '2.0', reason: 'взаимная зависимость' },
        ],
      }],
    });

    render(<UpdatesEditor />);
    await screen.findByText('automation-service');
    fireEvent.click(rowUpdateButton());

    expect(await screen.findByText(/обновятся вместе/i)).toBeInTheDocument();
  });

  it('surfaces a refusal with the conflicting pair and blocks applying', async () => {
    mocked.plan.mockResolvedValue({
      channel: 'release',
      ok: false,
      refusal: 'В канале нет совместимой версии db-gateway.',
      conflict: ['automation-service', 'db-gateway'],
      empty: false,
      groups: [],
    });

    render(<UpdatesEditor />);
    await screen.findByText('automation-service');
    fireEvent.click(rowUpdateButton());

    expect(await screen.findByText(/нет совместимой версии/i)).toBeInTheDocument();
    expect(screen.getByText(/automation-service ↔ db-gateway/)).toBeInTheDocument();
  });

  it('switches the channel through the API', async () => {
    render(<UpdatesEditor />);
    await waitFor(() => expect(mocked.getSettings).toHaveBeenCalled());

    fireEvent.click(screen.getByRole('radio', { name: /Разработка/i }));

    await waitFor(() => expect(mocked.saveSettings).toHaveBeenCalledWith({ channel: 'dev' }));
  });

  it('degrades to a plain notice when the delivery service is absent', async () => {
    // Стек, поднятый без службы обновлений, должен объяснять это, а не падать ошибкой.
    mocked.getSettings.mockRejectedValue(new Error('503'));
    mocked.components.mockRejectedValue(new Error('503'));

    render(<UpdatesEditor />);

    expect(await screen.findByText(/Служба обновлений недоступна/i)).toBeInTheDocument();
  });

  it('shows the service text when another update or rollback is already running', async () => {
    mocked.plan.mockResolvedValue({
      channel: 'release', ok: true, refusal: null, conflict: [], empty: false,
      groups: [{ atomic: false, members: [
        { component: 'automation-service', container: 'automation-service', from: '1.0.10', to: '1.0.11', reason: 'запрошено' },
      ] }],
    });
    mocked.apply.mockRejectedValue(httpError(409, { status: 'busy', error: 'Обновление или откат уже выполняется.' }));

    render(<UpdatesEditor />);
    await screen.findByText('automation-service');
    fireEvent.click(rowUpdateButton());
    fireEvent.click(within(await screen.findByRole('dialog')).getByRole('button', { name: /^Обновить$/ }));

    expect(await screen.findByText('Обновление или откат уже выполняется.')).toBeInTheDocument();
    expect(screen.queryByText(/Не удалось/i)).not.toBeInTheDocument();
  });

  it('explains that there is nothing to roll back instead of a generic failure', async () => {
    useConfirmStore.setState({ ask: () => Promise.resolve(true) });
    mocked.history.mockResolvedValue([okRun()]);
    mocked.rollback.mockRejectedValue(httpError(409, {
      status: 'nothing-to-rollback', error: 'Нет успешного обновления, к которому можно откатиться.',
    }));

    render(<UpdatesEditor />);
    fireEvent.click(await screen.findByRole('button', { name: /Откатить/i }));

    expect(await screen.findByText(/Нет успешного обновления/)).toBeInTheDocument();
  });

  it('marks a rollback with the run it returned to', async () => {
    useConfirmStore.setState({ ask: () => Promise.resolve(true) });
    const target = okRun();
    mocked.history.mockResolvedValue([
      okRun({ id: 'run-2', status: 'ok', rollbackOf: 'run-1', startedAt: '2026-11-02T10:00:00Z' }),
      target,
    ]);
    mocked.rollback.mockResolvedValue({ status: 'started', rollbackOf: 'run-1' });

    render(<UpdatesEditor />);
    const label = new Date(target.startedAt).toLocaleString();
    expect(await screen.findByText((_, el) =>
      el?.tagName === 'SPAN' && (el.textContent ?? '').includes(`откат к прогону ${label}`))).toBeInTheDocument();

    fireEvent.click(screen.getByRole('button', { name: /Откатить/i }));
    expect(await screen.findByText(`Откат к прогону ${label} запущен`)).toBeInTheDocument();
  });
});
