// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

/**
 * Узел и всё его поддерево — то, что нельзя предлагать узлу в родители: зона внутри собственной
 * подзоны или щиток под своей же линией дали бы цикл, и db-api отвечает на это 400. Здесь такие
 * варианты просто не попадают в список выбора.
 *
 * Обход защищён от уже существующих циклов в данных (посещённые не обходятся повторно).
 */
export function subtreeIds<T extends { id: string }>(
  items: readonly T[],
  rootId: string | null | undefined,
  parentOf: (item: T) => string | null | undefined,
): Set<string> {
  const result = new Set<string>();
  if (!rootId) return result;
  const children = new Map<string, string[]>();
  for (const item of items) {
    const parent = parentOf(item);
    if (!parent) continue;
    const list = children.get(parent);
    if (list) list.push(item.id); else children.set(parent, [item.id]);
  }
  const stack = [rootId];
  while (stack.length > 0) {
    const id = stack.pop()!;
    if (result.has(id)) continue;
    result.add(id);
    for (const child of children.get(id) ?? []) stack.push(child);
  }
  return result;
}
