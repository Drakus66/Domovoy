// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

/**
 * Какой координатор запускать — чистая функция от того, что сейчас воткнуто, что владелец выбрал раньше и что
 * написано в `.env`. Ни файлов, ни процессов: всё это в main.mjs, здесь только правило.
 */

/** Типы адаптеров Zigbee2MQTT 2.x (`serial.adapter`). `ezsp` снят в 2.0 в пользу `ember`. */
export const ADAPTER_TYPES = ['ember', 'zstack', 'deconz', 'zigate', 'zboss'];

const PLACEHOLDER = /change-me/i;

/**
 * @param {object} input
 * @param {Array} input.ports        результат classifyPort для каждого порта
 * @param {object|null} input.selection сохранённый выбор: {kind:'usb', ident, byId?, adapter?, options?, label?}
 *                                   или {kind:'tcp', address, adapter, label?}
 * @param {string|undefined} input.hint ZIGBEE_DEVICE_PATH из окружения
 * @param {string|undefined} input.configAdapter serial.adapter из configuration.yaml — тип, если иначе не узнать
 * @returns {{action:'run', target:object, selection:object, persist:boolean}
 *          | {action:'wait', state:'absent'|'candidate', reason?:string}}
 */
export function decide({ ports, selection, hint, configAdapter }) {
  const candidates = ports.filter((p) => p.match !== 'unknown');

  if (selection?.kind === 'tcp') {
    return run(tcpTarget(selection), selection, false);
  }

  if (selection?.kind === 'usb') {
    const port = ports.find((p) => p.ident === selection.ident)
      ?? (selection.byId ? ports.find((p) => p.byId === selection.byId) : undefined);
    if (port) {
      const adapter = selection.adapter || port.adapter;
      if (!adapter) return { action: 'wait', state: 'candidate', reason: 'needs-adapter' };
      return run(usbTarget(port, adapter, selection.options), selection, false);
    }
    // Выбранного нет. Другой адаптер не подставляем молча: сеть Zigbee живёт в координаторе.
    return candidates.length
      ? { action: 'wait', state: 'candidate', reason: 'other-adapter' }
      : { action: 'wait', state: 'absent' };
  }

  const hinted = resolveHint(hint, ports, configAdapter);
  if (hinted) return hinted;

  const known = candidates.filter((p) => p.match === 'known');
  // Один узнанный стик берётся сам, даже если рядом воткнута плата на общем UART-чипе: та не Zigbee по отпечатку.
  if (known.length === 1) {
    const port = known[0];
    return run(usbTarget(port, port.adapter), selectionFor(port, port.adapter, 'auto'), true);
  }
  if (candidates.length) return { action: 'wait', state: 'candidate', reason: known.length > 1 ? 'several' : 'confirm' };
  return { action: 'wait', state: 'absent' };
}

/**
 * `ZIGBEE_DEVICE_PATH` старых домов: не привязка, а уже данное владельцем подтверждение. Срабатывает, только
 * пока выбора нет, и запоминается — дальше владелец перевыбирает в UI.
 */
function resolveHint(hint, ports, configAdapter) {
  const value = hint?.trim();
  if (!value || PLACEHOLDER.test(value)) return null;

  if (/^tcp:\/\//i.test(value)) {
    const adapter = configAdapter;
    if (!adapter) return null;
    const selection = { kind: 'tcp', address: value, adapter, label: value, source: 'env' };
    return run(tcpTarget(selection), selection, true);
  }

  const name = value.split('/').pop();
  const port = value.includes('/serial/by-id/')
    ? ports.find((p) => p.byId && p.byId.toLowerCase() === name.toLowerCase())
    : ports.find((p) => p.name === name);
  if (!port) return null;
  const adapter = port.adapter || configAdapter;
  if (!adapter) return null;
  return run(usbTarget(port, adapter), selectionFor(port, adapter, 'env'), true);
}

export function selectionFor(port, adapter, source) {
  return {
    kind: 'usb',
    ident: port.ident,
    byId: port.byId,
    label: port.label,
    adapter,
    options: port.options ?? {},
    source,
  };
}

function usbTarget(port, adapter, options) {
  return {
    kind: 'usb',
    port: port.device,
    adapter,
    options: { ...(port.options ?? {}), ...(options ?? {}) },
    label: port.label,
    ident: port.ident,
  };
}

function tcpTarget(selection) {
  return {
    kind: 'tcp',
    port: selection.address,
    adapter: selection.adapter,
    options: {},
    label: selection.label || selection.address,
  };
}

function run(target, selection, persist) {
  return { action: 'run', target, selection, persist };
}

/** Один ключ на цель: сменился ключ — ребёнка надо перезапустить. */
export function targetKey(target) {
  return target ? `${target.kind}|${target.port}|${target.adapter}|${JSON.stringify(target.options ?? {})}` : '';
}

/**
 * Проверка запроса выбора из UI. Возвращает выбор для сохранения или текст ошибки. USB выбирается только из
 * того, что воткнуто сейчас: выбирать отсутствующее нечего показать человеку.
 */
export function validateSelect(body, ports) {
  if (!body || typeof body !== 'object') return { error: 'body must be a JSON object' };
  const adapter = body.adapter == null || body.adapter === '' ? undefined : String(body.adapter);
  if (adapter !== undefined && !ADAPTER_TYPES.includes(adapter)) {
    return { error: `adapter must be one of ${ADAPTER_TYPES.join(', ')}` };
  }

  if (body.kind === 'usb') {
    const port = ports.find((p) => p.ident === body.ident);
    if (!port) return { error: 'no such port connected' };
    const chosen = adapter ?? port.adapter;
    if (!chosen) return { error: 'adapter type is required for this device' };
    return { selection: selectionFor(port, chosen, 'user') };
  }

  if (body.kind === 'tcp') {
    const host = typeof body.host === 'string' ? body.host.trim() : '';
    const port = Number(body.port);
    if (!host || host.length > 253 || !/^[A-Za-z0-9.\-:[\]]+$/.test(host)) return { error: 'invalid host' };
    if (!Number.isInteger(port) || port < 1 || port > 65535) return { error: 'invalid port' };
    if (!adapter) return { error: 'adapter type is required for a network coordinator' };
    const h = host.includes(':') && !host.startsWith('[') ? `[${host}]` : host;
    const address = `tcp://${h}:${port}`;
    return { selection: { kind: 'tcp', address, adapter, label: address, source: 'user' } };
  }

  return { error: "kind must be 'usb' or 'tcp'" };
}
