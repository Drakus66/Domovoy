// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

/**
 * Параметры запроса без пустых значений: `undefined` и пустая строка не уходят в URL вовсе, иначе
 * шлюз получил бы `?q=` и фильтровал бы по пустой строке. Раньше в трёх клиентах API жила своя копия.
 */
export function queryParams<T extends object>(q: T): Record<string, unknown> {
  return Object.fromEntries(Object.entries(q).filter(([, v]) => v !== undefined && v !== ''));
}
