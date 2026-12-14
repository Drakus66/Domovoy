// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

import apiClient from '../../api/client';

/**
 * Where the ESPHome Device Builder opens: behind the WebUI's own nginx, on the same origin. The builder
 * listens on no network port — only on a socket nginx proxies, and only for a browser holding the builder
 * pass this page hands out (an HttpOnly cookie on this path).
 */
export const BUILDER_PATH = '/esphome/';

/**
 * Whether this browser may reach the builder at all. Over https the WebUI came through the remote edge,
 * which refuses /esphome — the builder stays inside the home network.
 */
export function builderReachable(loc: Pick<Location, 'protocol'> = window.location): boolean {
  return loc.protocol === 'http:';
}

/**
 * Asks the house for a builder pass (the gateway sets it as an HttpOnly cookie on /esphome). Only the owner —
 * a user with `system.admin` — gets one; anyone else gets 403.
 */
export async function openBuilderSession(): Promise<void> {
  await apiClient.post('/api/firmware/builder/session');
}

/**
 * Whether the builder answers behind the pass. `/esphome/version` is the builder's own health answer:
 * 200 — up; a redirect back to Domovoy — no pass; 502 — the `esphome` profile is off (no socket).
 */
export async function probeBuilder(timeoutMs = 5000): Promise<boolean> {
  const controller = new AbortController();
  const timer = setTimeout(() => controller.abort(), timeoutMs);
  try {
    const response = await fetch(`${BUILDER_PATH}version`, {
      credentials: 'same-origin',
      cache: 'no-store',
      redirect: 'manual',
      signal: controller.signal,
    });
    return response.ok;
  } catch {
    return false;
  } finally {
    clearTimeout(timer);
  }
}
