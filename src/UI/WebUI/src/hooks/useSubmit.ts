// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

import { useCallback, useEffect, useRef, useState } from 'react';
import { apiErrorMessage } from '../api/errors';

export interface Submit {
  /** Идёт отправка — кнопку «Сохранить» держать выключенной. */
  busy: boolean;
  /** Ошибка последней отправки — показывать ВНУТРИ диалога, а не за модалкой. */
  error: string | null;
  /**
   * Выполнить отправку. Пока предыдущая не завершилась, повторный вызов игнорируется (двойной
   * клик больше не даёт два POST). Возвращает true при успехе. `errorText` — сообщение места
   * действия; отказ по правам (403) и недоступность службы (502/504) получают свои тексты.
   */
  run: (action: () => Promise<unknown>, errorText: string) => Promise<boolean>;
  /** Сбросить ошибку — при открытии/закрытии диалога. */
  reset: () => void;
}

/**
 * Флаг отправки и ошибка для диалогов создания/правки.
 *
 * Флаг хранится и в ref: состояние обновляется асинхронно, и второй клик, пришедший до перерисовки,
 * увидел бы ещё `busy === false`.
 */
export function useSubmit(): Submit {
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState<string | null>(null);
  const busyRef = useRef(false);
  const mounted = useRef(true);

  useEffect(() => {
    mounted.current = true;
    return () => { mounted.current = false; };
  }, []);

  const run = useCallback(async (action: () => Promise<unknown>, errorText: string): Promise<boolean> => {
    if (busyRef.current) return false;
    busyRef.current = true;
    setBusy(true);
    setError(null);
    try {
      await action();
      return true;
    } catch (err) {
      if (mounted.current) setError(apiErrorMessage(err, errorText));
      return false;
    } finally {
      busyRef.current = false;
      if (mounted.current) setBusy(false);
    }
  }, []);

  const reset = useCallback(() => setError(null), []);

  return { busy, error, run, reset };
}
