// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

import type { ZoneAccess } from '../../api/zones';

/** Fresh own rules — the same as the house default, so switching to "own" changes nothing until edited. */
export const DEFAULT_ZONE_ACCESS: ZoneAccess = { allowGuests: false, residents: 'all', userIds: [] };

/** Two access values are the same rule (order of user ids does not matter). */
export function sameAccess(a: ZoneAccess | null | undefined, b: ZoneAccess | null | undefined): boolean {
  if (!a || !b) return !a && !b;
  if (a.allowGuests !== b.allowGuests || a.residents !== b.residents) return false;
  if (a.residents !== 'selected') return true;
  const left = [...a.userIds].sort();
  const right = [...b.userIds].sort();
  return left.length === right.length && left.every((id, i) => id === right[i]);
}
