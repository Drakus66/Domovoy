// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

import { useAuthStore } from './authStore';

/**
 * Имена прав — те же строки, что `WellKnownPermissions` в Domovoy.Contracts (Security/Permissions.cs).
 * Шлюз проверяет их на изменяющих эндпоинтах и отвечает 403; интерфейс по ним заранее прячет или
 * выключает действия, которые всё равно были бы отклонены.
 */
export const PERMISSIONS = {
  devicesView: 'devices.view',
  devicesControl: 'devices.control',
  zonesManage: 'zones.manage',
  modesManage: 'modes.manage',
  automationsManage: 'automations.manage',
  blocksManage: 'blocks.manage',
  modelsManage: 'models.manage',
  proposalsApprove: 'proposals.approve',
  pluginsManage: 'plugins.manage',
  activityView: 'activity.view',
  usersManage: 'users.manage',
  systemAdmin: 'system.admin',
} as const;

export type Permission = typeof PERMISSIONS[keyof typeof PERMISSIONS];

/**
 * Есть ли у вошедшего пользователя право (`system.admin` включает всё). Пока «кто я» не загружен —
 * false: кнопка включится, как только права придут, а не мелькнёт доступной и не получит 403.
 */
export function useCan(permission: Permission): boolean {
  return useAuthStore((s) => s.hasPermission(permission));
}
