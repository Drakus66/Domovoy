// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

import type { ActivityEntry } from '../../api/activity';

/**
 * Стабильные ключи строк ленты. Индекс в ключе ломал сопоставление при каждом опросе: новые записи
 * приходят сверху, и React перерисовывал ВСЕ строки (у каждой сдвигался индекс). Здесь ключ — из
 * содержимого; совпавшие записи (одна секунда, одно событие) различаются порядковым номером дубля.
 */
export function activityKeys(entries: ActivityEntry[]): string[] {
  const seen = new Map<string, number>();
  return entries.map((e) => {
    const base = [e.timestamp, e.source, e.kind ?? '', e.deviceId ?? '', e.service ?? '', e.title].join('|');
    const n = seen.get(base) ?? 0;
    seen.set(base, n + 1);
    return n === 0 ? base : `${base}#${n}`;
  });
}
