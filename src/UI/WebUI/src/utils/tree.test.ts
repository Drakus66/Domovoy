// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

import { describe, it, expect } from 'vitest';
import { subtreeIds } from './tree';

const items = [
  { id: 'house', parent: null },
  { id: 'floor1', parent: 'house' },
  { id: 'kitchen', parent: 'floor1' },
  { id: 'garage', parent: 'house' },
  // цикл в данных не должен подвесить обход
  { id: 'a', parent: 'b' },
  { id: 'b', parent: 'a' },
];

describe('subtreeIds', () => {
  it('узел и все его потомки, но не соседи и не предки', () => {
    expect([...subtreeIds(items, 'floor1', (i) => i.parent)].sort()).toEqual(['floor1', 'kitchen']);
    expect(subtreeIds(items, 'house', (i) => i.parent).has('garage')).toBe(true);
    expect(subtreeIds(items, undefined, (i) => i.parent).size).toBe(0);
  });

  it('не зацикливается на цикле в данных', () => {
    expect([...subtreeIds(items, 'a', (i) => i.parent)].sort()).toEqual(['a', 'b']);
  });
});
