// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

import { describe, it, expect, vi, beforeEach } from 'vitest';

interface FakeConn {
  id: number;
  handlers: Map<string, Array<(...a: unknown[]) => void>>;
  closeHandler?: () => void;
  on: (name: string, h: (...a: unknown[]) => void) => void;
  off: (name: string, h: (...a: unknown[]) => void) => void;
  onclose: (h: () => void) => void;
  stop: () => Promise<void>;
}

const conns: FakeConn[] = [];
const started: Array<{ conn: FakeConn; isCancelled: () => boolean }> = [];

vi.mock('../../api/deviceHub', () => ({
  buildDeviceHubConnection: () => {
    const conn: FakeConn = {
      id: conns.length + 1,
      handlers: new Map(),
      on(name, h) { this.handlers.set(name, [...(this.handlers.get(name) ?? []), h]); },
      off(name, h) { this.handlers.set(name, (this.handlers.get(name) ?? []).filter((x) => x !== h)); },
      onclose(h) { this.closeHandler = h; },
      stop: () => Promise.resolve(),
    };
    conns.push(conn);
    return conn;
  },
  startDeviceHub: (conn: FakeConn, isCancelled: () => boolean) => {
    started.push({ conn, isCancelled });
    return Promise.resolve();
  },
}));

import { acquireHub } from './useDeviceCollection';

beforeEach(() => {
  conns.length = 0;
  started.length = 0;
});

describe('acquireHub — общий хаб устройств', () => {
  it('onclose старого соединения не перезапускает его после перехода на другую страницу', () => {
    const releaseOld = acquireHub();          // страница A
    releaseOld();                             // уход со страницы A
    const releaseNew = acquireHub();          // страница B поднимает новое соединение

    expect(conns).toHaveLength(2);
    const [oldConn] = conns;
    started.length = 0;

    oldConn.closeHandler?.();                 // запоздалый onclose остановленного соединения
    expect(started.filter((s) => s.conn === oldConn)).toHaveLength(0);

    // А живое соединение по-прежнему переподключается при обрыве.
    conns[1].closeHandler?.();
    expect(started.filter((s) => s.conn === conns[1])).toHaveLength(1);
    releaseNew();
  });

  it('держит одно соединение на всех подписчиков и снимает обработчики экрана при отписке', () => {
    const extra = vi.fn();
    const releaseA = acquireHub();
    const releaseB = acquireHub({ ZigbeeNetworkEvent: extra });
    expect(conns).toHaveLength(1);

    conns[0].handlers.get('ZigbeeNetworkEvent')?.forEach((h) => h(true));
    expect(extra).toHaveBeenCalledWith(true);

    releaseB();
    releaseB(); // повторная отписка не уводит счётчик в минус
    extra.mockClear();
    conns[0].handlers.get('ZigbeeNetworkEvent')?.forEach((h) => h(false));
    expect(extra).not.toHaveBeenCalled();

    releaseA();
    expect(started[0].isCancelled()).toBe(true);
  });
});
