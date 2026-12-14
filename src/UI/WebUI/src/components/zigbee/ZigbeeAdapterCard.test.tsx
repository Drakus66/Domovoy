// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

import { describe, it, expect, vi, afterEach, beforeEach } from 'vitest';
import { render, screen, fireEvent, waitFor } from '../../test/utils';
import apiClient from '../../api/client';
import { useAuthStore } from '../../store/authStore';
import {
  UNAVAILABLE_ADAPTER, ZigbeeAdapterState, isZigbeeInUse, zigbeeAdapterApi, zigbeeOfflineReason,
} from '../../api/zigbee';
import ZigbeeAdapterCard from './ZigbeeAdapterCard';

const owner = {
  id: 'u1', username: 'owner', displayName: 'Хозяин', email: null,
  roleIds: ['admin'], permissions: ['system.admin'],
};
const resident = { ...owner, id: 'u2', username: 'kid', roleIds: ['resident'], permissions: ['devices.control'] };

const base: ZigbeeAdapterState = { ...UNAVAILABLE_ADAPTER, state: 'absent', launcherVersion: '1.0.0' };

const ch340 = {
  ident: 'usb:1a86:7523:@1-3:00', device: '/dev/ttyUSB1', label: 'USB Serial', manufacturer: null, product: 'USB Serial',
  vendorId: '1a86', productId: '7523', match: 'generic' as const, adapter: null,
};

describe('isZigbeeInUse — the «Zigbee» menu item', () => {
  it('stays hidden in a house that never had a coordinator, and while loading', () => {
    expect(isZigbeeInUse(undefined)).toBe(false);
    expect(isZigbeeInUse(base)).toBe(false);
  });

  it('appears once a stick is plugged in, chosen (even if pulled out again) or running', () => {
    expect(isZigbeeInUse({ ...base, state: 'candidate' })).toBe(true);
    expect(isZigbeeInUse({ ...base, state: 'running' })).toBe(true);
    expect(isZigbeeInUse({
      ...base,
      selected: { kind: 'usb', label: 'Sonoff', adapter: 'ember', ident: 'x', address: null, source: 'auto', present: false },
    })).toBe(true);
  });

  it('keeps the old behaviour without the launcher (older topology or gateway)', () => {
    expect(isZigbeeInUse(UNAVAILABLE_ADAPTER)).toBe(true);
  });
});

describe('zigbeeOfflineReason', () => {
  const zigbeeOffline = { isOnline: false, adapterSource: 'Zigbee2Mqtt' };

  it('blames the stick or the bridge only for Zigbee devices that are offline', () => {
    expect(zigbeeOfflineReason(zigbeeOffline, base)).toBe('stickUnplugged');
    expect(zigbeeOfflineReason(zigbeeOffline, { ...base, state: 'candidate' })).toBe('stickUnplugged');
    expect(zigbeeOfflineReason(zigbeeOffline, { ...base, state: 'failed' })).toBe('bridgeFailed');
    expect(zigbeeOfflineReason(zigbeeOffline, { ...base, state: 'starting' })).toBe('bridgeStarting');
  });

  it('says nothing when the coordinator is fine, unknown, or the device is not Zigbee or online', () => {
    expect(zigbeeOfflineReason(zigbeeOffline, { ...base, state: 'running' })).toBeNull();
    expect(zigbeeOfflineReason(zigbeeOffline, UNAVAILABLE_ADAPTER)).toBeNull();
    expect(zigbeeOfflineReason(zigbeeOffline, undefined)).toBeNull();
    expect(zigbeeOfflineReason({ isOnline: false, adapterSource: 'EspHome' }, base)).toBeNull();
    expect(zigbeeOfflineReason({ isOnline: true, adapterSource: 'Zigbee2Mqtt' }, base)).toBeNull();
  });
});

describe('zigbeeAdapterApi.get', () => {
  afterEach(() => { vi.restoreAllMocks(); });

  it('treats a gateway without the endpoint (rest-api < 10) as «unavailable»', async () => {
    vi.spyOn(apiClient, 'get').mockRejectedValue({ response: { status: 404 } });
    expect(await zigbeeAdapterApi.get()).toEqual(UNAVAILABLE_ADAPTER);
  });
});

describe('ZigbeeAdapterCard', () => {
  let get: ReturnType<typeof vi.spyOn>;
  let post: ReturnType<typeof vi.spyOn>;
  const serve = (state: ZigbeeAdapterState) => get.mockResolvedValue({ status: 200, data: state });

  beforeEach(() => {
    get = vi.spyOn(apiClient, 'get');
    post = vi.spyOn(apiClient, 'post').mockResolvedValue({ status: 200, data: { ...base, state: 'starting' } });
    useAuthStore.setState({ status: 'authenticated', user: owner });
  });

  afterEach(() => {
    vi.restoreAllMocks();
    useAuthStore.setState({ status: 'authenticated', user: null });
  });

  it('asks to plug the stick in when nothing is there', async () => {
    serve(base);
    render(<ZigbeeAdapterCard />);
    expect(await screen.findByText(/Zigbee-стик не подключён/)).toBeInTheDocument();
  });

  it('names the pulled-out stick', async () => {
    serve({
      ...base,
      selected: { kind: 'usb', label: 'Sonoff Dongle Plus V2', adapter: 'ember', ident: 'x', address: null, source: 'auto', present: false },
    });
    render(<ZigbeeAdapterCard />);
    expect(await screen.findByText(/Стик «Sonoff Dongle Plus V2» отключён/)).toBeInTheDocument();
    expect(screen.getByRole('button', { name: 'Забыть стик' })).toBeInTheDocument();
  });

  it('lets the owner confirm a stick on a generic chip with the suggested adapter type', async () => {
    serve({ ...base, state: 'candidate', reason: 'confirm', candidates: [ch340], configAdapter: 'zstack' });
    render(<ZigbeeAdapterCard />);

    expect(await screen.findByText(/распространённом USB-UART чипе/)).toBeInTheDocument();
    fireEvent.click(screen.getByRole('button', { name: 'Использовать' }));

    await waitFor(() => expect(post).toHaveBeenCalledWith(
      '/api/zigbee/adapter/select', { kind: 'usb', ident: ch340.ident, adapter: 'zstack' }));
    expect(await screen.findByText(/Запуск Zigbee2MQTT/)).toBeInTheDocument();
  });

  it('does not let a resident choose the coordinator', async () => {
    useAuthStore.setState({ status: 'authenticated', user: resident });
    serve({ ...base, state: 'candidate', reason: 'confirm', candidates: [ch340], configAdapter: 'zstack' });
    render(<ZigbeeAdapterCard />);

    expect(await screen.findByRole('button', { name: 'Использовать' })).toBeDisabled();
    expect(screen.getByText(/только владелец/)).toBeInTheDocument();
    expect(screen.queryByRole('button', { name: 'Сетевой координатор…' })).not.toBeInTheDocument();
  });

  it('connects a network coordinator by address, port and type', async () => {
    serve({ ...base, configAdapter: 'zstack' });
    render(<ZigbeeAdapterCard />);

    fireEvent.click(await screen.findByRole('button', { name: 'Сетевой координатор…' }));
    fireEvent.change(screen.getByLabelText('Адрес'), { target: { value: ' 192.168.1.50 ' } });
    fireEvent.click(screen.getByRole('button', { name: 'Подключить' }));

    await waitFor(() => expect(post).toHaveBeenCalledWith(
      '/api/zigbee/adapter/select', { kind: 'tcp', host: '192.168.1.50', port: 6638, adapter: 'zstack' }));
  });

  it('shows the launcher\'s reason when it refuses', async () => {
    serve({ ...base, state: 'candidate', reason: 'confirm', candidates: [ch340], configAdapter: 'zstack' });
    post.mockRejectedValue({ response: { status: 400, data: { error: 'no such port connected' } } });
    render(<ZigbeeAdapterCard />);

    fireEvent.click(await screen.findByRole('button', { name: 'Использовать' }));
    expect(await screen.findByText('Координатор отказал: no such port connected')).toBeInTheDocument();
  });

  it('says plainly when the launcher is not there', async () => {
    get.mockRejectedValue({ response: { status: 404 } });
    render(<ZigbeeAdapterCard />);
    expect(await screen.findByText(/Состояние координатора недоступно/)).toBeInTheDocument();
  });
});
