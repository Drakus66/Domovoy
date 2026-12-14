// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

import { useEffect, useState } from 'react';
import { historyApi, LatestEvent } from '../../api/history';
import { createBatchedLoader } from '../../store/batchedLoader';

/**
 * Coalescing "last changed by …" provenance for a single device (roadmap dashboard fill, block C).
 * Every tile calls this with its own id; requests made within a short window batch into ONE
 * `POST /api/events/latest-by-device` instead of an /api/events call per tile. Cached per id and
 * refreshed once a minute while on screen by one shared timer (not one per tile) — the same loader as
 * useTelemetryBatch ({@link createBatchedLoader}).
 */

const TTL_MS = 60_000;

const loader = createBatchedLoader<string, LatestEvent | null>({
  ttlMs: TTL_MS,
  missing: null,
  fetchMany: async (entries) => {
    const rows = await historyApi.getLatestByDevice(entries.map(([id]) => id));
    return new Map(rows.map((r) => [r.deviceId, r]));
  },
});

/** Reset all module-level state — test seam only. */
export function __resetProvenance() {
  loader.reset();
}

/** The most recent event-log row for one device (undefined until loaded, null if it has no history). */
export function useDeviceProvenance(deviceId: string | undefined): LatestEvent | null | undefined {
  const [ev, setEv] = useState<LatestEvent | null | undefined>(undefined);

  useEffect(() => {
    setEv(undefined);
    if (!deviceId) return;
    return loader.subscribe(deviceId, deviceId, setEv);
  }, [deviceId]);

  return ev;
}
