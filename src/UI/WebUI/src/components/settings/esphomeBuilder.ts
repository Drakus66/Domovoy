// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

/** Port of the ESPHome Device Builder (compose profile `esphome`) on the house server. */
export const BUILDER_PORT = 6052;

/**
 * Where the builder answers for this browser: the same host the WebUI came from, on the builder's port.
 * Null when the WebUI itself came over https — that is the remote edge, and the builder is deliberately
 * not reachable from outside the house network.
 */
export function builderUrl(loc: Pick<Location, 'protocol' | 'hostname'> = window.location): string | null {
  if (loc.protocol !== 'http:') return null;
  return `http://${loc.hostname}:${BUILDER_PORT}/`;
}

/**
 * Whether the builder answers at all. An opaque (`no-cors`) request is enough: it resolves when something
 * listens on the port and rejects when nothing does, and needs no cooperation from the builder.
 */
export async function probeBuilder(url: string, timeoutMs = 3000): Promise<boolean> {
  const controller = new AbortController();
  const timer = setTimeout(() => controller.abort(), timeoutMs);
  try {
    await fetch(`${url}version`, { mode: 'no-cors', cache: 'no-store', signal: controller.signal });
    return true;
  } catch {
    return false;
  } finally {
    clearTimeout(timer);
  }
}
