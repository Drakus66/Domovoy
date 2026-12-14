// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

import { describe, it, expect, vi, afterEach } from 'vitest';
import { renderHook, act } from '@testing-library/react';
import { createSharedResource } from './sharedResource';
import { mergeStaleDevices } from './liveData';
import type { CapabilityDevice } from '../api/capabilityDevices';

/** Управляемый запрос: тест сам решает, когда и чем он ответит. */
function deferred<T>() {
  let resolve!: (v: T) => void;
  const promise = new Promise<T>((r) => { resolve = r; });
  return { promise, resolve };
}

const setHidden = (hidden: boolean) => {
  Object.defineProperty(document, 'hidden', { configurable: true, get: () => hidden });
  document.dispatchEvent(new Event('visibilitychange'));
};

afterEach(() => {
  setHidden(false);
  vi.useRealTimers();
});

describe('createSharedResource — устаревшие ответы', () => {
  it('ответ опроса, ушедшего до set(), не затирает более свежее локальное значение', async () => {
    const first = deferred<string>();
    const fetcher = vi.fn(() => first.promise);
    const res = createSharedResource(fetcher, 60_000);

    const pending = res.refresh();
    res.set(() => 'local');          // оптимистичная правка, пока запрос летит
    first.resolve('stale-server');
    await pending;

    expect(res.peek()).toBe('local');
  });

  it('refresh после set() не присоединяется к устаревшему запросу, а запускает новый', async () => {
    const first = deferred<string>();
    const second = deferred<string>();
    const fetcher = vi.fn()
      .mockImplementationOnce(() => first.promise)
      .mockImplementationOnce(() => second.promise);
    const res = createSharedResource<string>(fetcher, 60_000);

    const p1 = res.refresh();
    res.set(() => 'local');
    const p2 = res.refresh();
    expect(fetcher).toHaveBeenCalledTimes(2);

    second.resolve('fresh');
    first.resolve('stale');
    await Promise.all([p1, p2]);
    expect(res.peek()).toBe('fresh');
  });

  it('ресурс со слиянием применяет устаревший ответ через mergeStale', async () => {
    const first = deferred<number[]>();
    const res = createSharedResource<number[]>(() => first.promise, 60_000, {
      mergeStale: (fetched, current) => [...fetched, ...(current ?? [])],
    });

    const pending = res.refresh();
    res.set(() => [9]);
    first.resolve([1]);
    await pending;
    expect(res.peek()).toEqual([1, 9]);
  });

  it('mergeStaleDevices берёт состав из ответа, а живое состояние — из текущего значения', () => {
    const dev = (id: string, state: Record<string, unknown>, extra: Partial<CapabilityDevice> = {}) =>
      ({ id, name: id, state, isOnline: true, capabilities: [], ...extra }) as unknown as CapabilityDevice;
    const fetched = [dev('a', { on: false, level: 10 }, { alias: 'Новое имя' }), dev('b', { on: true })];
    const current = [dev('a', { on: true }, { alias: 'Старое' })];

    const merged = mergeStaleDevices(fetched, current);
    expect(merged.map((d) => d.id)).toEqual(['a', 'b']);
    expect(merged[0].alias).toBe('Новое имя');
    expect(merged[0].state).toEqual({ on: true, level: 10 });
  });
});

describe('createSharedResource — скрытая вкладка', () => {
  it('не опрашивает, пока документ скрыт, и сразу перечитывает при возвращении', async () => {
    vi.useFakeTimers();
    const fetcher = vi.fn(() => Promise.resolve(1));
    const res = createSharedResource(fetcher, 1000);

    const { unmount } = renderHook(() => res.use());
    expect(fetcher).toHaveBeenCalledTimes(1);

    act(() => setHidden(true));
    await act(async () => { vi.advanceTimersByTime(5000); });
    expect(fetcher).toHaveBeenCalledTimes(1);

    await act(async () => { setHidden(false); });
    expect(fetcher).toHaveBeenCalledTimes(2);
    await act(async () => { vi.advanceTimersByTime(1000); });
    expect(fetcher).toHaveBeenCalledTimes(3);

    unmount();
  });
});
