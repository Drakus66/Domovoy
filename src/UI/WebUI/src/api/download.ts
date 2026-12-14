// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

import apiClient from './client';

/**
 * Скачать файл с API через axios-клиент и отдать его браузеру как загрузку.
 *
 * Почему не `<a href>`. Ссылка не несёт заголовок `Authorization`, поэтому при включённой
 * авторизации шлюз отвечал 401; к тому же адрес склеивался вручную из базы и в сборке для nginx
 * получался `//api/...`. Здесь запрос идёт тем же клиентом, что и остальные (токен, обновление по
 * 401, относительная база), а ответ превращается в blob-ссылку на время клика.
 */
export async function downloadFromApi(url: string, fileName: string): Promise<void> {
  const resp = await apiClient.get<Blob>(url, { responseType: 'blob', timeout: 0 });
  const href = URL.createObjectURL(resp.data);
  try {
    const a = document.createElement('a');
    a.href = href;
    a.download = fileName;
    a.rel = 'noopener';
    document.body.appendChild(a);
    a.click();
    a.remove();
  } finally {
    // Отзыв в следующем такте: часть браузеров начинает загрузку асинхронно после click().
    setTimeout(() => URL.revokeObjectURL(href), 0);
  }
}
