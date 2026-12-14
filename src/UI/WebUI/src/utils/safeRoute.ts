// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

/**
 * Маршрут из кнопки «Открыть» баннера, если он безопасен: только путь внутри приложения.
 *
 * Параметры действия приходят от сервера и плагинов. Раньше маршрут уходил прямо в
 * `window.location.assign`, и `javascript:…` от плагина выполнялся в контексте приложения с токеном
 * пользователя (захват сессии), а `//evil.example` уводил на чужой сайт. Теперь принимается только
 * путь, начинающийся с одного «/», без обратных слэшей и управляющих символов; остальное — `null`.
 */
export function safeInternalRoute(route: string | null | undefined): string | null {
  if (typeof route !== 'string') return null;
  const r = route.trim();
  if (!r.startsWith('/') || r.startsWith('//')) return null;
  // «/\evil.example» браузеры тоже читают как адрес без схемы; управляющие символы — способ обойти проверку.
  // eslint-disable-next-line no-control-regex
  if (/[\\\u0000-\u001f\u007f]/.test(r)) return null;
  return r;
}
