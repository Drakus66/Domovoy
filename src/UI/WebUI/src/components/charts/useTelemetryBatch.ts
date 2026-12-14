// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

import { useEffect, useState } from 'react';
import { historyApi, AggregateBucket } from '../../api/history';
import { createBatchedLoader } from '../../store/batchedLoader';

/**
 * Coalescing telemetry loader (roadmap dashboard fill). Many components each ask for one
 * (device, capability) trend series; instead of an aggregate request per series (an N+1 that hits the
 * hub's Mongo hard once a device grid renders), every series requested within a short window goes
 * into ONE `POST /api/telemetry/aggregate/batch` per option group. Results are cached per key and,
 * while a series is on screen, refreshed once a minute by a single shared timer (paused in a hidden
 * tab) — see {@link createBatchedLoader}.
 *
 * The reusable data primitive the sparklines (Epic C) and composed multi-series charts sit on.
 */

export interface TelemetryBatchOptions {
  /** Look-back window in hours (default 24). */
  hours?: number;
  bucket?: 'minute' | 'hour' | 'day';
  agg?: 'avg' | 'min' | 'max';
  /** Max points kept per series (most-recent). */
  maxPoints?: number;
  /** Skip the fetch entirely (e.g. tile not yet in the viewport, or capability is non-numeric). */
  enabled?: boolean;
}

type ResolvedOptions = Required<Omit<TelemetryBatchOptions, 'enabled'>>;

const TTL_MS = 60_000;

const DEFAULTS: ResolvedOptions = { hours: 24, bucket: 'hour', agg: 'avg', maxPoints: 48 };

// Разделитель ключа — экранированный `\0`, а не литеральный NUL-байт. С литеральным файл
// определялся как бинарный: он выпадал из grep, из diff в ревью и из подсветки — то есть переставал
// быть кодом для всех инструментов, кроме компилятора.
const SEP = '\0';

const groupKey = (o: ResolvedOptions) => `${o.bucket}${SEP}${o.hours}${SEP}${o.agg}${SEP}${o.maxPoints}`;
const keyOf = (deviceId: string, capabilityId: string, o: ResolvedOptions) =>
  `${deviceId}${SEP}${capabilityId}${SEP}${groupKey(o)}`;

interface SeriesRequest { deviceId: string; capabilityId: string; opts: ResolvedOptions; }

const loader = createBatchedLoader<SeriesRequest, AggregateBucket[]>({
  ttlMs: TTL_MS,
  // Неудавшийся пакет прячет спарклайны (пустая серия), но не кэшируется — повторится на следующем цикле.
  missing: [],
  // Один пакет на сочетание (bucket, hours, agg, maxPoints) — у спарклайнов оно общее, поэтому обычно
  // это один запрос на весь экран.
  groupOf: (r) => groupKey(r.opts),
  fetchMany: async (entries) => {
    const { opts } = entries[0][1];
    // Окно считается на каждый запрос: «за 24 часа» сдвигается вместе с обновлением.
    const from = new Date(Date.now() - opts.hours * 3600 * 1000).toISOString();
    const results = await historyApi.getAggregateBatch({
      series: entries.map(([, r]) => ({ deviceId: r.deviceId, capabilityId: r.capabilityId })),
      from, bucket: opts.bucket, agg: opts.agg, maxPoints: opts.maxPoints,
    });
    const byPair = new Map(results.map((r) => [`${r.deviceId}${SEP}${r.capabilityId}`, r.buckets]));
    return new Map(entries.map(([key, r]) => [key, byPair.get(`${r.deviceId}${SEP}${r.capabilityId}`) ?? []]));
  },
});

/** Reset all module-level state — test seam only. */
export function __resetTelemetryBatch() {
  loader.reset();
}

/**
 * Subscribe to one (device, capability) trend series. Returns the buckets (null while loading) and a
 * loading flag. Coalesces with every other series requested in the same tick.
 */
export function useTelemetryBatch(
  deviceId: string | undefined,
  capabilityId: string | undefined,
  options: TelemetryBatchOptions = {},
): { buckets: AggregateBucket[] | null; loading: boolean } {
  const { enabled = true, ...rest } = options;
  const opts: ResolvedOptions = { ...DEFAULTS, ...rest };
  const [buckets, setBuckets] = useState<AggregateBucket[] | null>(null);

  const active = enabled && !!deviceId && !!capabilityId;
  const key = active ? keyOf(deviceId!, capabilityId!, opts) : '';

  useEffect(() => {
    if (!active) { setBuckets(null); return; }
    setBuckets(null);
    return loader.subscribe(key, { deviceId: deviceId!, capabilityId: capabilityId!, opts }, setBuckets);
    // opts is captured through `key`, which already encodes every option value.
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [key, active]);

  return { buckets, loading: active && buckets === null };
}
