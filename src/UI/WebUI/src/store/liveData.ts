// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

import i18n from 'i18next';
import { automationsApi, AutomationRule } from '../api/automations';
import { activityApi, ActivityEntry } from '../api/activity';
import { energyApi, EnergyCostResult } from '../api/energy';
import { metricsApi, ServiceStatus } from '../api/metrics';
import { scenesApi, Scene } from '../api/scenes';
import { capabilityDevicesApi, CapabilityDevice } from '../api/capabilityDevices';
import { modeApi, HomeState } from '../api/mode';
import { Proposal, proposalsApi } from '../api/proposals';
import { zonesApi, Zone } from '../api/zones';
import { zigbeeAdapterApi, ZigbeeAdapterState } from '../api/zigbee';
import { deviceLabel } from '../components/devices/deviceNaming';
import { createSharedResource } from './sharedResource';
import { useUIStore } from './uiStore';

/**
 * «Горячая четвёрка» главной страницы, каждая — один опрос на всё приложение
 * (см. [`sharedResource`](./sharedResource.ts) о том, почему это понадобилось).
 *
 * Интервалы оставлены прежними: смысл правки — убрать дублирование одинаковых запросов, а не
 * менять частоту, с которой дом обновляется на экране.
 */

/** Очередь предложений. Раньше её поллили четыре компонента ради одного и того же `.length`. */
export const pendingProposals = createSharedResource<Proposal[]>(
  () => proposalsApi.list('Proposed'),
  60_000,
);

/** Режим дома. Раньше — три независимых опроса, включая родителя и его же ребёнка. */
export const homeMode = createSharedResource<HomeState>(() => modeApi.getMode(), 60_000);

/** Список режимов (встроенные + свои). Меняется редко — опрос редкий, но общий для страницы и плитки. */
export const homeModeOptions = createSharedResource<string[]>(() => modeApi.getOptions(), 10 * 60_000);

/**
 * Переключить режим дома: сразу показать выбранный всем подписчикам (очаг, полоса состояния, плитка,
 * страница «Режимы»), затем записать ответ сервера. При ошибке — перечитать правду и пробросить
 * ошибку вызывающему. Раньше страница и плитка держали каждая свою копию режима, и после
 * переключения в одной другая показывала старый до следующего опроса.
 */
export async function switchHomeMode(mode: string): Promise<HomeState> {
  homeMode.set((prev) => (prev ? { ...prev, mode } : prev));
  try {
    const next = await modeApi.setMode(mode);
    homeMode.set(() => next);
    return next;
  } catch (err) {
    void homeMode.refresh();
    throw err;
  }
}

/**
 * Реестр устройств — общий для всех страниц. Полл остаётся страховкой; живое состояние приходит
 * по SignalR и вливается сюда через {@link applyDeviceState}, поэтому подписчик видит дом
 * одинаково независимо от того, на какой он странице (раньше главная была живой, а реестр отставал
 * до двадцати секунд — пользователь видел два состояния одного дома).
 */
export const capabilityDevices = createSharedResource<CapabilityDevice[]>(
  () => capabilityDevicesApi.getDevices().then(announceNewDevices),
  20_000,
  {
    onReset: () => { knownDeviceIds = null; },
    mergeStale: mergeStaleDevices,
  },
);

/**
 * Ответ опроса, ушедшего до очередного живого события: состав и описание устройств берём из ответа
 * (новые устройства, имена, зоны), а состояние и признак «в сети» — из текущего значения, куда уже
 * влились события SignalR, пришедшие, пока запрос летел. Иначе ответ откатывал бы только что
 * пришедшее состояние, а в оживлённом доме опрос не применялся бы вовсе.
 */
export function mergeStaleDevices(
  fetched: CapabilityDevice[],
  current: CapabilityDevice[] | undefined,
): CapabilityDevice[] {
  if (!current) return fetched;
  const live = new Map(current.map((d) => [d.id, d]));
  return fetched.map((d) => {
    const cur = live.get(d.id);
    return cur ? { ...d, state: { ...d.state, ...cur.state }, isOnline: cur.isOnline } : d;
  });
}

// Идентификаторы, известные по последней успешной загрузке; null до первой — иначе перезапуск
// объявлял бы новосельем весь дом сразу. Живёт здесь, а не на странице: приветствие относится к
// коллекции, а не к тому, кто на неё сейчас смотрит.
let knownDeviceIds: Set<string> | null = null;

function announceNewDevices(list: CapabilityDevice[]): CapabilityDevice[] {
  if (knownDeviceIds) {
    for (const d of list) {
      if (!knownDeviceIds.has(d.id)) {
        useUIStore.getState().showNotification('info', i18n.t('common:newResident', { name: deviceLabel(d) }));
      }
    }
  }
  knownDeviceIds = new Set(list.map((d) => d.id));
  return list;
}

/**
 * Правила автоматизаций. Их читают не только «Автоматизации», но и очередь предложений (заголовок
 * карточки), рельса главной и карточка устройства («какие правила трогают это устройство») —
 * раньше каждый грузил полный список сам, а карточка устройства — на каждое открытие.
 */
export const automationRules = createSharedResource<AutomationRule[]>(() => automationsApi.getRules(), 60_000);

/** Полночь сегодняшнего дня по местному времени — граница «сегодня» для сводок главной. */
const todayStart = (): string => {
  const midnight = new Date();
  midnight.setHours(0, 0, 0, 0);
  return midnight.toISOString();
};

/**
 * Сводки главной и шапки. Раньше каждую держал свой `setInterval` в компоненте — без паузы на
 * скрытой вкладке и с повторами при двух экземплярах (шапка видна на каждой странице). Окна
 * («сегодня», «последняя минута») считаются на каждый запрос, а не застывают на монтировании.
 */

/** Состояние служб (очаг в шапке: «тлеет», «остыл»). */
export const servicesStatus = createSharedResource<ServiceStatus[]>(() => metricsApi.getServicesStatus(), 30_000);

/** Окно, в котором сработавшая автоматизация держит очаг «занятым» между опросами. */
export const RECENT_AUTOMATION_WINDOW_MS = 60_000;

/** Сработала ли автоматизация в последнюю минуту — очаг «за работой». */
export const recentAutomationActivity = createSharedResource<ActivityEntry[]>(
  () => activityApi.get({
    source: 'automation', from: new Date(Date.now() - RECENT_AUTOMATION_WINDOW_MS).toISOString(), limit: 5,
  }),
  30_000,
);

/** Последние действия автоматизаций за сегодня (рельса главной). */
export const automationActivityToday = createSharedResource<ActivityEntry[]>(
  () => activityApi.get({ source: 'automation', from: todayStart(), limit: 6 }),
  60_000,
);

/** Сколько раз автоматизации действовали сегодня (дайджест под заголовком) — счётчик, не выгрузка. */
export const automationCountToday = createSharedResource<number>(
  () => activityApi.count({ source: 'automation', from: todayStart() }),
  60_000,
);

/** Энергия и деньги за сегодня (рельса главной). */
export const energyCostToday = createSharedResource<EnergyCostResult>(
  () => energyApi.getCost({ from: todayStart() }),
  60_000,
);

/** Сцены — рельса главной, плитки сцен и редакторы правил читают один список. */
export const scenes = createSharedResource<Scene[]>(() => scenesApi.getScenes(), 5 * 60_000);

/** Зоны — необязательные метаданные группировки, но их читает почти каждая страница устройств. */
export const zones = createSharedResource<Zone[]>(() => zonesApi.getZones(), 60_000);

/**
 * Словарь архетипов из контракта. Меняется только с релизом, поэтому опрос редкий; запасной список
 * в `api/capabilityDevices` работает, пока ответ не пришёл.
 */
export const deviceArchetypes = createSharedResource<string[]>(
  () => capabilityDevicesApi.getArchetypes(),
  30 * 60_000,
);

/** Влить пришедшее по SignalR состояние одного устройства в общий реестр. */
export function applyDeviceState(deviceId: string, state: Record<string, unknown>): void {
  capabilityDevices.set((prev) =>
    prev?.map((d) => (d.id === deviceId ? { ...d, state: { ...d.state, ...state }, isOnline: true } : d)));
}

/** Оптимистично отразить отправленную команду до того, как устройство отчитается. */
export function applyDeviceCommand(deviceId: string, set: Record<string, unknown>): void {
  capabilityDevices.set((prev) =>
    prev?.map((d) => (d.id === deviceId ? { ...d, state: { ...d.state, ...set } } : d)));
}

/** Локально применить правку полей устройства (зона, псевдоним, архетип) до подтверждения сервером. */
export function patchDevice(deviceId: string, patch: Partial<CapabilityDevice>): void {
  capabilityDevices.set((prev) => prev?.map((d) => (d.id === deviceId ? { ...d, ...patch } : d)));
}

/** Применить псевдонимы, назначенные диалогом переименования. */
export function patchAliases(updates: Record<string, string>): void {
  capabilityDevices.set((prev) => prev?.map((d) => (d.id in updates ? { ...d, alias: updates[d.id] } : d)));
}

/**
 * Zigbee-координатор (стик plug-and-play): меню «Zigbee», карточка адаптера и причина «стик отключён» у
 * устройств. Живое изменение приходит по SignalR (`ZigbeeAdapterStateChanged`, см. useDeviceCollection), опрос —
 * для экранов без хаба: вставленный стик появляется в меню за десять секунд.
 */
export const zigbeeAdapter = createSharedResource<ZigbeeAdapterState>(() => zigbeeAdapterApi.get(), 10_000);
