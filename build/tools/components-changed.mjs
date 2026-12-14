#!/usr/bin/env node
// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

/**
 * Помощник contract-guard.sh (Эпик 3K): изменился ли build/components.json по существу.
 *
 * Правка одного комментария — не объявление совместимости: ключи, начинающиеся с «_» (`_comment`,
 * `_busComment`, `_pathsComment`…), отбрасываются на любой глубине, порядок ключей не важен.
 *
 * Использование: node components-changed.mjs <старый.json> <новый.json>
 *   выход 0 — изменения по существу есть; 1 — их нет; 2 — файл не читается как JSON.
 * Пустой или отсутствующий старый файл (компоненты появились в этом коммите) — изменение по существу.
 */

import { readFileSync } from 'node:fs';

const [, , oldPath, newPath] = process.argv;

function load(path) {
  let text = '';
  try {
    text = readFileSync(path, 'utf8');
  } catch {
    return undefined;
  }
  if (text.trim() === '') return undefined;
  return JSON.parse(text);
}

function canonical(value) {
  if (Array.isArray(value)) return value.map(canonical);
  if (value && typeof value === 'object') {
    const out = {};
    for (const key of Object.keys(value).sort()) {
      if (key.startsWith('_')) continue;
      out[key] = canonical(value[key]);
    }
    return out;
  }
  return value;
}

let before;
let after;
try {
  before = load(oldPath);
  after = load(newPath);
} catch (e) {
  console.error(`components-changed: ${e.message}`);
  process.exit(2);
}

const same = JSON.stringify(canonical(before)) === JSON.stringify(canonical(after));
process.exit(same ? 1 : 0);
