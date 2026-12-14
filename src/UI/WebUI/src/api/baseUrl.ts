// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

/**
 * Базовый адрес API — одно место на всё приложение (axios-клиент, вход/обновление токена, хабы SignalR).
 *
 * Хвостовой «/» срезается: в сборке для nginx база равна «/», и склейка `${base}/api/...` давала
 * `//api/...` — адрес «без схемы», который браузер понимает как хост `api`. После среза база пустая,
 * и пути остаются относительными к своему же источнику. В dev база — `http://localhost:5000`.
 */
export function apiBaseUrl(raw: string | undefined = import.meta.env.VITE_API_BASE_URL): string {
  return (raw || 'http://localhost:5000').replace(/\/+$/, '');
}

export const API_BASE = apiBaseUrl();
