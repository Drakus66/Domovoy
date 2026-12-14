// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

import axios, { AxiosError, AxiosRequestConfig, InternalAxiosRequestConfig } from 'axios';
import i18n from 'i18next';
import { getCurrentUserId } from './currentUser';
import { getAccessToken, tryRefresh, notifyAuthLost } from './auth';
import { API_BASE } from './baseUrl';
import { accessErrorMessage } from './errors';
import { useUIStore } from '../store/uiStore';

declare module 'axios' {
  interface AxiosRequestConfig {
    /**
     * Повторять ли запрос при сетевой ошибке или таймауте. По умолчанию — только для GET/HEAD/OPTIONS:
     * повтор POST («Обучить», установка плагина) запускал бы действие на сервере второй раз, хотя
     * первый запрос, скорее всего, дошёл и ещё выполняется.
     */
    retry?: boolean;
  }
}

/** Сколько раз повторять идемпотентный запрос при сетевой ошибке (задержки 2, 4, 8 с). */
export const MAX_NETWORK_RETRIES = 3;

// Create axios instance with base configuration
const apiClient = axios.create({
  baseURL: API_BASE,
  timeout: 30000,
  headers: {
    'Content-Type': 'application/json',
  },
});

const IDEMPOTENT = new Set(['get', 'head', 'options']);

/** Можно ли повторить запрос при сетевой ошибке: явный флаг `retry` важнее метода. */
export function isRetryable(config: AxiosRequestConfig): boolean {
  if (config.retry !== undefined) return config.retry;
  return IDEMPOTENT.has((config.method ?? 'get').toLowerCase());
}

// «Недостаточно прав» показывается баннером один раз на серию: одна кнопка может дать несколько
// отказов подряд (действие + перечитывание), и стопка одинаковых баннеров ничего не добавляет.
const FORBIDDEN_TOAST_GAP_MS = 5000;
let lastForbiddenToast = 0;

let lastForbiddenText = '';
function announceForbidden(text: string): void {
  const now = Date.now();
  if (text === lastForbiddenText && now - lastForbiddenToast < FORBIDDEN_TOAST_GAP_MS) return;
  lastForbiddenToast = now;
  lastForbiddenText = text;
  useUIStore.getState().showNotification('warning', text);
}

// Request interceptor
apiClient.interceptors.request.use(
  (config: InternalAxiosRequestConfig) => {
    // Local auth (mobile-app / remote-access track): attach the bearer token when we have one. With auth off
    // there is no token, so the header is simply omitted and the open gateway serves the request.
    const token = getAccessToken();
    if (token) config.headers.Authorization = `Bearer ${token}`;

    // Self-declared user (attribution, Epic 2G tail): a fallback for the auth-off case so the gateway can still
    // stamp commands with user:{id}. When auth is on, the gateway prefers the verified JWT subject over this.
    const userId = getCurrentUserId();
    if (userId) config.headers['X-Domovoy-User'] = userId;

    return config;
  },
  (error: AxiosError) => {
    console.error('Request error:', error);
    return Promise.reject(error);
  }
);

// Response interceptor with retry logic
apiClient.interceptors.response.use(
  (response) => response,
  async (error: AxiosError) => {
    const config = error.config as (AxiosRequestConfig & {
      _retryCount?: number;
      _authRetry?: boolean;
    }) | undefined;

    // Отменённый вызывающим запрос (AbortController) — не ошибка сети, повторять и логировать нечего.
    if (axios.isCancel(error)) return Promise.reject(error);

    // 401 → the access token is missing/expired. Try a single silent refresh (shared across concurrent 401s),
    // then replay the original request once. If refresh fails, tell the app the session is gone (→ login).
    if (error.response?.status === 401 && config && !config._authRetry) {
      config._authRetry = true;
      const outcome = await tryRefresh();
      if (outcome.kind === 'ok') {
        const token = getAccessToken();
        if (token) config.headers = { ...config.headers, Authorization: `Bearer ${token}` };
        return apiClient.request(config);
      }
      // Служба учётных записей временно недоступна: сессию не трогаем, вызывающему отдаём ошибку
      // обновления (503/сеть), а не исходный 401 — иначе он принял бы её за «сессия кончилась».
      if (outcome.kind === 'unavailable') return Promise.reject(outcome.error);
      notifyAuthLost();
      return Promise.reject(error);
    }

    // Сетевая ошибка или таймаут: повторяем только идемпотентные запросы, до MAX_NETWORK_RETRIES раз.
    if (!error.response && config && isRetryable(config)) {
      const attempt = config._retryCount ?? 0;
      if (attempt < MAX_NETWORK_RETRIES) {
        config._retryCount = attempt + 1;
        const delay = Math.pow(2, config._retryCount) * 1000; // 2s, 4s, 8s
        await new Promise((resolve) => setTimeout(resolve, delay));
        return apiClient.request(config);
      }
    }

    // Handle specific HTTP error codes
    if (error.response) {
      const { status, data } = error.response;

      switch (status) {
        case 400:
          console.error('Bad Request:', data);
          break;
        case 401:
          console.error('Unauthorized');
          break;
        case 403:
          console.error('Forbidden - insufficient permissions');
          announceForbidden(accessErrorMessage(error) ?? i18n.t('common:apiError.forbidden'));
          break;
        case 404:
          console.error('Resource not found');
          break;
        case 500:
          console.error('Server error');
          break;
        case 502:
        case 504:
          console.error('Upstream service unavailable');
          break;
        case 503: {
          console.error('Service unavailable');
          // 503 с причиной «unavailable» у команд — служба доступа не ответила, команда не ушла.
          // Сказать об этом обязательно: молча не сработавший выключатель хуже явного отказа.
          const access = accessErrorMessage(error);
          if (access) announceForbidden(access);
          break;
        }
        default:
          console.error(`HTTP Error ${status}:`, data);
      }
    } else if (error.code === 'ECONNABORTED') {
      console.error('Request timeout');
    } else {
      console.error('Network error:', error.message);
    }

    return Promise.reject(error);
  }
);

/** Сбросить подавление повторных баннеров «Недостаточно прав» — для тестов. */
export function resetForbiddenToast(): void {
  lastForbiddenToast = 0;
  lastForbiddenText = '';
}

export default apiClient;
