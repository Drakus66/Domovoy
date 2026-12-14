// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

/**
 * Сборщик мелких запросов в пакет с кэшем и плановым обновлением.
 *
 * Зачем. Плитки сетки устройств по отдельности просят «свою» серию телеметрии и «кто последний менял
 * это устройство». Запрос на каждую плитку — N+1 к Mongo хаба; поэтому всё, что попросили за короткое
 * окно, уходит одним пакетом. Раньше эту механику держали две почти одинаковые копии
 * (`useTelemetryBatch`, `useDeviceProvenance`), и у телеметрии не было обновления: спарклайн, однажды
 * загруженный, оставался прежним, пока плитку не перемонтируют.
 *
 * Как. Ключ — строка, запрос — что угодно, что понимает `fetchMany`. Пока на ключ кто-то подписан,
 * значение раз в `ttlMs` перечитывается — одним общим таймером на загрузчик, а не таймером на плитку;
 * в скрытой вкладке таймер стоит, при возвращении устаревшее перечитывается сразу. Ошибка не
 * затирает уже показанное значение (и не кэшируется — следующий цикл повторит попытку).
 */

export interface BatchedLoaderOptions<R, V> {
  /** Загрузить пачку: ключ → значение. Ключа нет в ответе — значение `missing`. */
  fetchMany: (requests: Array<[string, R]>) => Promise<Map<string, V>>;
  /** Значение для ключа, которого не оказалось в ответе, и для первой загрузки, упавшей с ошибкой. */
  missing: V;
  /** Сколько значение считается свежим; с этим же периодом подписанные ключи перечитываются. */
  ttlMs: number;
  /** Окно сбора пакета. */
  flushDelayMs?: number;
  /**
   * Запросы с разной группой уходят разными пакетами (например, разные окна телеметрии). По
   * умолчанию — один пакет на всё.
   */
  groupOf?: (request: R) => string;
}

export interface BatchedLoader<R, V> {
  /** Подписаться на ключ: свежее значение из кэша отдаётся сразу, иначе ключ встаёт в пакет. */
  subscribe: (key: string, request: R, listener: (value: V) => void) => () => void;
  /** Сбросить всё состояние — для тестов. */
  reset: () => void;
}

export function createBatchedLoader<R, V>(options: BatchedLoaderOptions<R, V>): BatchedLoader<R, V> {
  const { fetchMany, missing, ttlMs, flushDelayMs = 50, groupOf = () => '' } = options;

  const cache = new Map<string, { value: V; at: number }>();
  const listeners = new Map<string, Set<(value: V) => void>>();
  const requests = new Map<string, R>();
  const pending = new Set<string>();
  const inFlight = new Set<string>();
  let flushTimer: ReturnType<typeof setTimeout> | null = null;
  let refreshTimer: ReturnType<typeof setInterval> | null = null;

  const notify = (key: string, value: V) => listeners.get(key)?.forEach((fn) => fn(value));

  const isFresh = (key: string, maxAge = ttlMs) => {
    const hit = cache.get(key);
    return !!hit && Date.now() - hit.at < maxAge;
  };

  const request = (key: string) => {
    if (pending.has(key) || inFlight.has(key)) return;
    pending.add(key);
    if (flushTimer === null) flushTimer = setTimeout(flush, flushDelayMs);
  };

  async function flush() {
    flushTimer = null;
    if (pending.size === 0) return;
    const keys = [...pending];
    pending.clear();
    keys.forEach((k) => inFlight.add(k));

    const groups = new Map<string, Array<[string, R]>>();
    for (const key of keys) {
      const req = requests.get(key);
      if (req === undefined) { inFlight.delete(key); continue; }
      const g = groupOf(req);
      (groups.get(g) ?? groups.set(g, []).get(g)!).push([key, req]);
    }

    await Promise.all([...groups.values()].map(async (entries) => {
      try {
        const values = await fetchMany(entries);
        for (const [key] of entries) {
          const value = values.has(key) ? values.get(key)! : missing;
          cache.set(key, { value, at: Date.now() });
          inFlight.delete(key);
          notify(key, value);
        }
      } catch {
        for (const [key] of entries) {
          inFlight.delete(key);
          // Уже показанное значение оставляем; без него — «пусто», как раньше.
          if (!cache.has(key)) notify(key, missing);
        }
      }
    }));
  }

  /** Перечитать все ключи, на которые кто-то подписан и которые успели устареть. */
  const refreshSubscribed = () => {
    if (typeof document !== 'undefined' && document.hidden) return;
    // Порог с запасом в пол-тика: значение, которому до TTL осталось меньше тика, обновляем сейчас,
    // иначе фактический период растягивался бы до полутора TTL.
    for (const key of listeners.keys()) if (!isFresh(key, ttlMs * 0.75)) request(key);
  };

  const onVisibility = () => { if (!document.hidden) refreshSubscribed(); };

  const startRefresh = () => {
    if (refreshTimer !== null) return;
    // Тик — пол-TTL: значение, загруженное посреди периода, не ждёт лишний полный цикл.
    refreshTimer = setInterval(refreshSubscribed, Math.max(1_000, Math.floor(ttlMs / 2)));
    if (typeof document !== 'undefined') document.addEventListener('visibilitychange', onVisibility);
  };
  const stopRefresh = () => {
    if (refreshTimer === null) return;
    clearInterval(refreshTimer);
    refreshTimer = null;
    if (typeof document !== 'undefined') document.removeEventListener('visibilitychange', onVisibility);
  };

  return {
    subscribe(key, req, listener) {
      requests.set(key, req);
      (listeners.get(key) ?? listeners.set(key, new Set()).get(key)!).add(listener);
      startRefresh();

      const hit = cache.get(key);
      if (hit) listener(hit.value);
      if (!isFresh(key)) request(key);

      return () => {
        const set = listeners.get(key);
        set?.delete(listener);
        if (set && set.size === 0) listeners.delete(key);
        if (listeners.size === 0) stopRefresh();
      };
    },
    reset() {
      cache.clear();
      listeners.clear();
      requests.clear();
      pending.clear();
      inFlight.clear();
      if (flushTimer !== null) { clearTimeout(flushTimer); flushTimer = null; }
      stopRefresh();
    },
  };
}
