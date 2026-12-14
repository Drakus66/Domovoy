// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

import { describe, it, expect, vi, beforeEach } from 'vitest';
import { render, screen, waitFor, fireEvent, act } from '../test/utils';
import Logs from './Logs';
import { activityApi, ActivityEntry } from '../api/activity';
import { activityKeys } from '../components/logs/activityKeys';

vi.mock('../api/activity', async (importOriginal) => ({
  ...(await importOriginal<typeof import('../api/activity')>()),
  activityApi: { get: vi.fn(), count: vi.fn() },
}));

vi.mock('../api/notifications', async (importOriginal) => ({
  ...(await importOriginal<typeof import('../api/notifications')>()),
  notificationsApi: {
    getChannels: vi.fn(() => Promise.resolve({ enabled: [] })),
    sendTest: vi.fn(),
  },
}));

vi.mock('../components/logs/DiaryView', () => ({ default: () => null }));

const get = vi.mocked(activityApi.get);

const entry = (title: string, over: Partial<ActivityEntry> = {}): ActivityEntry => ({
  timestamp: '2026-12-01T10:00:00Z', source: 'system', severity: 'info', title, ...over,
});

/** Отложенный ответ — чтобы управлять порядком прихода. */
function deferred<T>() {
  let resolve!: (v: T) => void;
  const promise = new Promise<T>((r) => { resolve = r; });
  return { promise, resolve };
}

const setHidden = (hidden: boolean) => {
  Object.defineProperty(document, 'hidden', { configurable: true, get: () => hidden });
  document.dispatchEvent(new Event('visibilitychange'));
};

beforeEach(() => {
  vi.clearAllMocks();
  setHidden(false);
  get.mockResolvedValue([]);
});

describe('Logs', () => {
  it('поиск уходит один раз после паузы ввода, а не на каждую букву', async () => {
    render(<Logs />);
    await waitFor(() => expect(get).toHaveBeenCalledTimes(1));

    const box = screen.getByPlaceholderText('Поиск…');
    fireEvent.change(box, { target: { value: 'л' } });
    fireEvent.change(box, { target: { value: 'ла' } });
    fireEvent.change(box, { target: { value: 'лампа' } });

    await waitFor(() => expect(get).toHaveBeenCalledTimes(2));
    expect(get.mock.calls[1][0]).toMatchObject({ q: 'лампа' });
  });

  it('медленный ответ на старый поиск не затирает ответ на новый', async () => {
    const slow = deferred<ActivityEntry[]>();
    render(<Logs />);
    await waitFor(() => expect(get).toHaveBeenCalledTimes(1));

    get.mockImplementationOnce(() => slow.promise);
    fireEvent.change(screen.getByPlaceholderText('Поиск…'), { target: { value: 'ла' } });
    await waitFor(() => expect(get).toHaveBeenCalledTimes(2));

    get.mockResolvedValueOnce([entry('Свежая запись')]);
    fireEvent.change(screen.getByPlaceholderText('Поиск…'), { target: { value: 'лампа' } });
    expect(await screen.findByText('Свежая запись')).toBeInTheDocument();

    await act(async () => { slow.resolve([entry('Устаревшая запись')]); await slow.promise; });
    expect(screen.queryByText('Устаревшая запись')).not.toBeInTheDocument();
    expect(screen.getByText('Свежая запись')).toBeInTheDocument();
  });

  it('скрытая вкладка не опрашивает ленту; вернулись — сразу свежий запрос', async () => {
    vi.useFakeTimers({ shouldAdvanceTime: true });
    try {
      render(<Logs />);
      await waitFor(() => expect(get).toHaveBeenCalledTimes(1));

      act(() => setHidden(true));
      await act(async () => { await vi.advanceTimersByTimeAsync(35_000); });
      expect(get).toHaveBeenCalledTimes(1);

      await act(async () => { setHidden(false); });
      await waitFor(() => expect(get).toHaveBeenCalledTimes(2));
    } finally {
      vi.useRealTimers();
    }
  });

  it('окно «за последние N часов» сдвигается с каждым опросом', async () => {
    vi.useFakeTimers({ shouldAdvanceTime: true });
    try {
      render(<Logs />);
      await waitFor(() => expect(get).toHaveBeenCalledTimes(1));
      await act(async () => { await vi.advanceTimersByTimeAsync(10_500); });
      await waitFor(() => expect(get).toHaveBeenCalledTimes(2));

      const first = Date.parse(get.mock.calls[0][0]!.from!);
      const second = Date.parse(get.mock.calls[1][0]!.from!);
      expect(second).toBeGreaterThan(first);
    } finally {
      vi.useRealTimers();
    }
  });
});

describe('activityKeys', () => {
  it('ключ строки не зависит от позиции и уникален для совпавших записей', () => {
    const a = entry('A');
    const b = entry('B');
    const before = activityKeys([a, b]);
    const after = activityKeys([entry('Новая', { timestamp: '2026-12-01T11:00:00Z' }), a, b]);
    expect(after.slice(1)).toEqual(before);

    const dup = activityKeys([a, { ...a }]);
    expect(new Set(dup).size).toBe(2);
  });
});
