// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

import { useCallback, useEffect, useRef } from 'react';

/** Один запуск запроса: сигнал отмены и проверка «ответ ещё нужен». */
export interface LatestTicket {
  /** Передавать в axios (`{ signal }`): предыдущий запуск отменяется, когда начинается новый. */
  signal: AbortSignal;
  /** true, пока этот запуск — последний и компонент смонтирован. Иначе ответ выбрасывать. */
  isCurrent: () => boolean;
}

/**
 * «Применяется только последний ответ». Каждый `next()` отменяет предыдущий запуск и выдаёт новый
 * билет; ответ, пришедший по устаревшему билету, вызывающий отбрасывает по `isCurrent()`.
 *
 * Зачем. Фильтры, поиск и проверки данных перезапускали запрос на каждое изменение, а ответы
 * приходили в произвольном порядке — медленный ответ на старый фильтр затирал быстрый на новый.
 * При размонтировании текущий запуск тоже отменяется.
 */
export function useLatestRequest(): () => LatestTicket {
  const current = useRef<AbortController | null>(null);

  useEffect(() => () => { current.current?.abort(); current.current = null; }, []);

  return useCallback(() => {
    current.current?.abort();
    const controller = new AbortController();
    current.current = controller;
    return {
      signal: controller.signal,
      isCurrent: () => current.current === controller && !controller.signal.aborted,
    };
  }, []);
}
