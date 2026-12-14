// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

import axios from 'axios';
import i18n from 'i18next';

/** HTTP-статус ответа, если ошибка пришла от сервера (`undefined` — сеть, таймаут, не axios). */
export function httpStatus(err: unknown): number | undefined {
  return axios.isAxiosError(err) ? err.response?.status : undefined;
}

/** Шлюз отказал по правам (403): у пользователя нет разрешения на это действие. */
export const isForbidden = (err: unknown): boolean => httpStatus(err) === 403;

/** Ресурса нет (404) — например, документ настроек ещё ни разу не сохранялся. */
export const isNotFound = (err: unknown): boolean => httpStatus(err) === 404;

/** Запрос отменён вызывающим (AbortController) — показывать нечего. */
export const isCancelled = (err: unknown): boolean => axios.isCancel(err);

/**
 * 400 db-api на попытку вложить зону в собственную подзону или узел электросети под своего потомка
 * (и в самого себя). Тексты сервера английские и технические — узнаём их и говорим по-человечески.
 */
export function isParentLoop(err: unknown): boolean {
  if (httpStatus(err) !== 400 || !axios.isAxiosError(err)) return false;
  const data = err.response?.data as { error?: unknown } | string | undefined;
  const text = typeof data === 'string' ? data : typeof data?.error === 'string' ? data.error : '';
  return /own (sub-zone|descendant|parent)/i.test(text);
}

/**
 * Причины отказа в команде, которые шлюз кладёт в тело 403 (`{error, reason, deviceId, zoneId}`) у
 * команд устройству, активации сцены и действия из уведомления. Для каждой — свой текст: человеку
 * важно понять, что дом не сломан, а команда запрещена политикой доступа.
 */
export const ACCESS_DENIAL_REASONS = [
  'owner_only', 'zone', 'guest', 'never', 'read_only', 'risk_above_door', 'permission',
] as const;
export type AccessDenialReason = typeof ACCESS_DENIAL_REASONS[number];

/** `reason` из тела ответа шлюза (403/503 с JSON), если он там есть. */
export function accessReason(err: unknown): string | undefined {
  if (!axios.isAxiosError(err)) return undefined;
  const data = err.response?.data as { reason?: unknown } | undefined;
  return data && typeof data === 'object' && typeof data.reason === 'string' ? data.reason : undefined;
}

/**
 * Текст отказа в доступе (403 с причиной или без, 503 `reason: "unavailable"` — служба доступа не
 * ответила, команда не отправлена). `undefined` — ошибка не про доступ.
 */
export function accessErrorMessage(err: unknown): string | undefined {
  const status = httpStatus(err);
  const reason = accessReason(err);
  if (status === 503 && reason === 'unavailable') return i18n.t('common:apiError.accessUnavailable');
  if (status !== 403) return undefined;
  if (reason && (ACCESS_DENIAL_REASONS as readonly string[]).includes(reason))
    return i18n.t(`common:apiError.access.${reason}`);
  return i18n.t('common:apiError.forbidden');
}

/**
 * Текст ошибки для места действия. Отказ по правам (с причиной из тела ответа, если она есть) и
 * недоступность службы за шлюзом (502/504) получают свои понятные сообщения — общий «не удалось
 * сохранить» на 403 выглядел бы как сбой, хотя это ожидаемый отказ. Остальное — переданный текст.
 */
export function apiErrorMessage(err: unknown, fallback: string): string {
  const access = accessErrorMessage(err);
  if (access) return access;
  if (isParentLoop(err)) return i18n.t('common:apiError.parentLoop');
  const status = httpStatus(err);
  if (status === 502 || status === 504) return i18n.t('common:apiError.upstream');
  return fallback;
}
