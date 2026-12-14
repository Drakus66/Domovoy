// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

import { describe, it, expect, vi } from 'vitest';
import { renderHook, act } from '@testing-library/react';
import { AxiosError, AxiosHeaders } from 'axios';
import { useSubmit } from './useSubmit';
import { useLatestRequest } from './useLatestRequest';

describe('useSubmit', () => {
  it('второй клик, пока первая отправка не завершилась, не отправляет второй раз', async () => {
    const { result } = renderHook(() => useSubmit());
    let finish!: () => void;
    const action = vi.fn(() => new Promise<void>((r) => { finish = r; }));

    let first!: Promise<boolean>;
    let second!: Promise<boolean>;
    act(() => {
      first = result.current.run(action, 'x');
      second = result.current.run(action, 'x');
    });
    expect(await second).toBe(false);
    await act(async () => { finish(); await first; });

    expect(action).toHaveBeenCalledTimes(1);
    expect(await first).toBe(true);
    expect(result.current.busy).toBe(false);
  });

  it('ошибка остаётся в хуке (для показа внутри диалога), 403 — «недостаточно прав»', async () => {
    const { result } = renderHook(() => useSubmit());
    const forbidden = new AxiosError('fail', '403', undefined, undefined, {
      status: 403, statusText: '', data: null, headers: {}, config: { headers: new AxiosHeaders() },
    });
    await act(async () => { await result.current.run(() => Promise.reject(forbidden), 'Не удалось сохранить'); });
    expect(result.current.error).toBe('Недостаточно прав для этого действия');

    await act(async () => { await result.current.run(() => Promise.reject(new Error('x')), 'Не удалось сохранить'); });
    expect(result.current.error).toBe('Не удалось сохранить');

    act(() => result.current.reset());
    expect(result.current.error).toBeNull();
  });
});

describe('useLatestRequest', () => {
  it('новый запуск отменяет прежний и делает его ответ ненужным; размонтирование отменяет текущий', () => {
    const { result, unmount } = renderHook(() => useLatestRequest());
    const a = result.current();
    const b = result.current();
    expect(a.signal.aborted).toBe(true);
    expect(a.isCurrent()).toBe(false);
    expect(b.isCurrent()).toBe(true);

    unmount();
    expect(b.signal.aborted).toBe(true);
    expect(b.isCurrent()).toBe(false);
  });
});
