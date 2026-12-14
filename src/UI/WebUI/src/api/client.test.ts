// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

import { describe, it, expect, vi, beforeEach, afterEach } from 'vitest';
import { http, HttpResponse } from 'msw';
import { server } from '../test/setup';
import apiClient, { isRetryable, MAX_NETWORK_RETRIES, resetForbiddenToast } from './client';
import { apiErrorMessage } from './errors';
import { apiBaseUrl } from './baseUrl';
import { useUIStore } from '../store/uiStore';
import { useAuthStore } from '../store/authStore';
import { clearSession, getRefreshToken, setSession } from './auth';

beforeEach(() => {
  useUIStore.getState().clearAllNotifications();
  resetForbiddenToast();
  vi.spyOn(console, 'error').mockImplementation(() => undefined);
});

afterEach(() => {
  vi.useRealTimers();
  vi.restoreAllMocks();
});

describe('apiClient — повтор при сетевой ошибке', () => {
  it('повторяет только идемпотентные методы, если явно не сказано иное', () => {
    expect(isRetryable({ method: 'get' })).toBe(true);
    expect(isRetryable({ method: 'HEAD' })).toBe(true);
    expect(isRetryable({ method: 'post' })).toBe(false);
    expect(isRetryable({ method: 'put' })).toBe(false);
    expect(isRetryable({ method: 'delete' })).toBe(false);
    expect(isRetryable({ method: 'post', retry: true })).toBe(true);
    expect(isRetryable({ method: 'get', retry: false })).toBe(false);
  });

  it('POST при сетевой ошибке не отправляется второй раз («Обучить» не запускается дважды)', async () => {
    let calls = 0;
    server.use(http.post('*/api/ml/train', () => { calls += 1; return HttpResponse.error(); }));

    await expect(apiClient.post('/api/ml/train')).rejects.toBeTruthy();
    expect(calls).toBe(1);
  });

  it('GET повторяется до трёх раз с нарастающей задержкой', async () => {
    vi.useFakeTimers({ shouldAdvanceTime: true });
    let calls = 0;
    server.use(http.get('*/api/flaky', () => { calls += 1; return HttpResponse.error(); }));

    const request = apiClient.get('/api/flaky').catch((e) => e);
    await vi.advanceTimersByTimeAsync(2_000 + 4_000 + 8_000 + 1_000);
    await request;

    expect(calls).toBe(1 + MAX_NETWORK_RETRIES);
  });
});

describe('apiClient — отказ по правам', () => {
  it('403 показывает понятное «Недостаточно прав», а не общий сбой (один баннер на серию)', async () => {
    server.use(http.post('*/api/scenes', () => new HttpResponse(null, { status: 403 })));

    const err1 = await apiClient.post('/api/scenes', {}).catch((e) => e);
    await apiClient.post('/api/scenes', {}).catch((e) => e);

    expect(apiErrorMessage(err1, 'Не удалось сохранить')).toBe('Недостаточно прав для этого действия');
    const banners = useUIStore.getState().notifications.filter((n) => n.message === 'Недостаточно прав для этого действия');
    expect(banners).toHaveLength(1);
  });

  it('502/504 от шлюза — «служба не отвечает», прочее — текст места действия', async () => {
    server.use(http.get('*/api/upstream', () => new HttpResponse(null, { status: 504 })));
    const err = await apiClient.get('/api/upstream').catch((e) => e);
    expect(apiErrorMessage(err, 'x')).toMatch(/не отвечает/);
    expect(apiErrorMessage(new Error('boom'), 'Текст места')).toBe('Текст места');
  });
});

describe('apiClient — отказ политики доступа к устройству', () => {
  const bannerTexts = () => useUIStore.getState().notifications.map((n) => n.message);

  it('403 с причиной показывает её, а не общее «недостаточно прав»', async () => {
    server.use(http.post('*/api/device-control/:id/set', () =>
      HttpResponse.json({ error: 'denied', reason: 'zone', deviceId: 'd1', zoneId: 'z1' }, { status: 403 })));

    const err = await apiClient.post('/api/device-control/d1/set', { on_off: true }).catch((e) => e);

    expect(apiErrorMessage(err, 'Не удалось')).toBe('В этой зоне вам управлять нельзя');
    expect(bannerTexts()).toContain('В этой зоне вам управлять нельзя');
  });

  it.each([
    ['owner_only', 'Это может только хозяин'],
    ['guest', 'Гостю это недоступно'],
    ['never', 'Этим устройством нельзя управлять удалённо'],
    ['read_only', 'Устройство только для чтения'],
    ['risk_above_door', 'Недостаточно прав'],
    ['permission', 'Недостаточно прав'],
    ['something_new', 'Недостаточно прав для этого действия'],
  ])('причина %s → понятный текст', async (reason, text) => {
    server.use(http.post('*/api/scenes/:id/activate', () =>
      HttpResponse.json({ error: 'denied', reason }, { status: 403 })));
    const err = await apiClient.post('/api/scenes/s1/activate').catch((e) => e);
    expect(apiErrorMessage(err, 'x')).toBe(text);
  });

  it('503 «unavailable» — команда не отправлена, об этом сказано явно', async () => {
    server.use(http.post('*/api/notifications/action', () =>
      HttpResponse.json({ error: 'no access data', reason: 'unavailable' }, { status: 503 })));

    const err = await apiClient.post('/api/notifications/action', {}).catch((e) => e);

    expect(apiErrorMessage(err, 'x')).toMatch(/команда не отправлена/);
    expect(bannerTexts().some((m) => /команда не отправлена/.test(m))).toBe(true);
  });
});

describe('apiClient — обновление токена', () => {
  const session = {
    accessToken: 'old', refreshToken: 'refresh-1', expiresAt: new Date().toISOString(),
    user: { id: 'u1', username: 'u', displayName: 'U', roleIds: [], permissions: [] },
  };

  beforeEach(() => { setSession(session); });
  afterEach(() => { clearSession(); });

  it('503 от /auth/refresh не разлогинивает: сессия цела, вызывающий получает 503, а не 401', async () => {
    server.use(
      http.get('*/api/secure', () => new HttpResponse(null, { status: 401 })),
      http.post('*/api/auth/refresh', () => new HttpResponse(null, { status: 503 })),
    );

    const err = await apiClient.get('/api/secure').catch((e) => e);

    expect(err.response?.status).toBe(503);
    expect(getRefreshToken()).toBe('refresh-1');
    expect(useAuthStore.getState().status).toBe('authenticated');
  });

  it('401 от /auth/refresh — сессии нет: токены стёрты, экран входа', async () => {
    server.use(
      http.get('*/api/secure', () => new HttpResponse(null, { status: 401 })),
      http.post('*/api/auth/refresh', () => new HttpResponse(null, { status: 401 })),
    );

    await apiClient.get('/api/secure').catch((e) => e);

    expect(getRefreshToken()).toBeNull();
    expect(useAuthStore.getState().status).toBe('unauthenticated');
  });

  it('«кто я» без ответа шлюза — не экран входа, а «недоступен» с сохранённой сессией', async () => {
    server.use(http.get('*/api/auth/me', () => new HttpResponse(null, { status: 502 })));

    await useAuthStore.getState().bootstrap();

    expect(useAuthStore.getState().status).toBe('unavailable');
    expect(getRefreshToken()).toBe('refresh-1');
  });
});

describe('apiErrorMessage — цикл в иерархии', () => {
  it('400 «own sub-zone»/«own descendant» от db-api → понятный текст по-русски', async () => {
    server.use(
      http.put('*/api/zones/:id', () =>
        HttpResponse.json({ error: 'a zone cannot be placed inside its own sub-zone' }, { status: 400 })),
      http.put('*/api/power-topology/:id', () =>
        HttpResponse.json({ error: 'a node cannot be placed under its own descendant' }, { status: 400 })),
    );
    const zoneErr = await apiClient.put('/api/zones/z1', {}).catch((e) => e);
    const nodeErr = await apiClient.put('/api/power-topology/n1', {}).catch((e) => e);
    expect(apiErrorMessage(zoneErr, 'x')).toMatch(/Нельзя вложить/);
    expect(apiErrorMessage(nodeErr, 'x')).toMatch(/Нельзя вложить/);
  });
});

describe('apiBaseUrl', () => {
  it('база «/» из сборки для nginx даёт относительные пути, а не //api', () => {
    expect(apiBaseUrl('/')).toBe('');
    expect(`${apiBaseUrl('/')}/api/backup`).toBe('/api/backup');
    expect(apiBaseUrl('http://localhost:5000/')).toBe('http://localhost:5000');
    expect(apiBaseUrl(undefined)).toBe('http://localhost:5000');
  });
});
