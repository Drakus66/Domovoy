// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

import { describe, it, expect } from 'vitest';
import { DEFAULT_ZONE_ACCESS, sameAccess } from './zoneAccess';

describe('sameAccess', () => {
  it('treats inheriting on both sides as the same rule', () => {
    expect(sameAccess(null, undefined)).toBe(true);
    expect(sameAccess(null, DEFAULT_ZONE_ACCESS)).toBe(false);
  });

  it('ignores the order of selected people and the list when everyone is admitted', () => {
    expect(sameAccess(
      { allowGuests: false, residents: 'selected', userIds: ['a', 'b'] },
      { allowGuests: false, residents: 'selected', userIds: ['b', 'a'] },
    )).toBe(true);
    expect(sameAccess(
      { allowGuests: true, residents: 'all', userIds: ['a'] },
      { allowGuests: true, residents: 'all', userIds: [] },
    )).toBe(true);
  });

  it('sees a change of guests or of the people selected', () => {
    expect(sameAccess(DEFAULT_ZONE_ACCESS, { ...DEFAULT_ZONE_ACCESS, allowGuests: true })).toBe(false);
    expect(sameAccess(
      { allowGuests: false, residents: 'selected', userIds: ['a'] },
      { allowGuests: false, residents: 'selected', userIds: ['a', 'b'] },
    )).toBe(false);
  });
});
