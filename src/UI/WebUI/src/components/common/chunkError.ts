// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

/**
 * Не загрузился чанк страницы. Типичная причина — после обновления Домового старые файлы сборки
 * пропали с сервера, а вкладка ещё держит старый index. «Попробовать снова» тут не поможет, нужна
 * перезагрузка страницы.
 */
export function isChunkLoadError(error: unknown): boolean {
  if (!(error instanceof Error)) return false;
  if (error.name === 'ChunkLoadError') return true;
  return /dynamically imported module|Importing a module script failed|Loading (CSS )?chunk [\w-]+ failed|error loading dynamically imported/i
    .test(error.message);
}
