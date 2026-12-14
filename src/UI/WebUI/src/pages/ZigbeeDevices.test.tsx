// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

import { describe, it, expect, vi, beforeEach } from 'vitest';
import { render, screen, waitFor, fireEvent, act } from '../test/utils';
import ZigbeeDevices from './ZigbeeDevices';
import { zigbeeApi, findCapabilityDeviceId, toCapabilityCommand, applyBridgeInfo, ZigbeeBridge } from '../api/zigbee';
import { capabilityDevicesApi } from '../api/capabilityDevices';
import { useAuthStore } from '../store/authStore';

const hubHandlers: Record<string, (...args: unknown[]) => void> = {};
const release = vi.fn();
vi.mock('../components/devices/useDeviceCollection', () => ({
  acquireHub: (handlers: Record<string, (...args: unknown[]) => void>) => {
    Object.assign(hubHandlers, handlers);
    return release;
  },
}));

vi.mock('../api/zigbee', async (importOriginal) => ({
  ...(await importOriginal<typeof import('../api/zigbee')>()),
  zigbeeApi: {
    getBridge: vi.fn(),
    getDevices: vi.fn(),
    permitJoin: vi.fn(),
    renameDevice: vi.fn(),
    removeDevice: vi.fn(),
  },
}));

vi.mock('../api/capabilityDevices', async (importOriginal) => ({
  ...(await importOriginal<typeof import('../api/capabilityDevices')>()),
  capabilityDevicesApi: {
    getDevices: vi.fn(),
    getArchetypes: vi.fn(() => Promise.resolve([])),
    sendCommand: vi.fn(() => Promise.resolve()),
  },
}));

const zb = vi.mocked(zigbeeApi);
const cap = vi.mocked(capabilityDevicesApi);

const bridge: ZigbeeBridge = {
  isOnline: true, version: '1.40', coordinator: { type: 'zStack3x0', address: '0x00' },
  network: { channel: 11, panId: 6754 }, permitJoin: false, permitJoinTimeout: 0, lastUpdated: '',
};

const lamp = {
  ieeeAddress: '0xa4c1383e04dbda65', friendlyName: 'Лампа', type: 'Router', supported: true,
  model: 'X', vendor: 'IKEA', description: 'LED bulb', state: { state: 'OFF' }, lastSeen: new Date().toISOString(),
};

beforeEach(() => {
  vi.clearAllMocks();
  Object.keys(hubHandlers).forEach((k) => delete hubHandlers[k]);
  zb.getBridge.mockResolvedValue(bridge);
  zb.getDevices.mockResolvedValue([lamp]);
  cap.getDevices.mockResolvedValue([
    { id: 'cap-lamp', name: 'Лампа', adapterSource: 'Zigbee2Mqtt', zoneId: '', capabilities: [], state: {}, isOnline: true, lastUpdated: '' },
  ]);
});

describe('ZigbeeDevices', () => {
  it('команда устройству идёт через /api/device-control по id capability-устройства', async () => {
    render(<ZigbeeDevices />);
    const toggle = await screen.findByRole('checkbox');
    await waitFor(() => expect(cap.getDevices).toHaveBeenCalled());
    await act(async () => { await Promise.resolve(); });

    fireEvent.click(toggle);
    await waitFor(() => expect(cap.sendCommand).toHaveBeenCalledWith('cap-lamp', { on_off: true }));
  });

  it('событие сети приходит объектом и показывает присоединившееся устройство', async () => {
    render(<ZigbeeDevices />);
    await screen.findByText('Лампа');
    zb.getDevices.mockClear();

    act(() => {
      hubHandlers.ZigbeeNetworkEvent({ eventType: 'device_joined', friendlyName: 'Датчик', ieeeAddress: '0x1' });
    });
    expect(await screen.findByText(/Датчик/)).toBeInTheDocument();
    expect(zb.getDevices).toHaveBeenCalled();
  });

  it('уходя со страницы, отписывается от хаба и снимает отложенные перечитывания', async () => {
    vi.useFakeTimers({ shouldAdvanceTime: true });
    try {
      zb.renameDevice.mockResolvedValue({});
      const { unmount } = render(<ZigbeeDevices />);
      await screen.findByText('Лампа');

      fireEvent.click(screen.getAllByRole('button', { name: /Переименовать/i })[0]);
      fireEvent.change(await screen.findByLabelText(/Новое имя/i), { target: { value: 'Торшер' } });
      fireEvent.keyDown(screen.getByLabelText(/Новое имя/i), { key: 'Enter' });
      await waitFor(() => expect(zb.renameDevice).toHaveBeenCalled());

      zb.getDevices.mockClear();
      unmount();
      expect(release).toHaveBeenCalled();
      await vi.advanceTimersByTimeAsync(5000);
      expect(zb.getDevices).not.toHaveBeenCalled();
    } finally {
      vi.useRealTimers();
    }
  });
});

describe('помощники Zigbee', () => {
  it('сопоставляют устройство по имени адаптера, затем по IEEE', () => {
    const devices = [
      { id: 'a', name: 'Лампа', adapterSource: 'Zigbee2Mqtt' },
      { id: 'b', name: '0x01', adapterSource: 'Zigbee2Mqtt' },
      { id: 'c', name: 'Лампа', adapterSource: 'EspHome' },
    ];
    expect(findCapabilityDeviceId(devices, { friendlyName: 'Лампа', ieeeAddress: '0x09' })).toBe('a');
    expect(findCapabilityDeviceId(devices, { friendlyName: 'Новое', ieeeAddress: '0x01' })).toBe('b');
    expect(findCapabilityDeviceId(devices, { friendlyName: 'Нет', ieeeAddress: '0x02' })).toBeNull();
  });

  it('переводят состояние z2m в команду capability (яркость 0..254 → проценты)', () => {
    expect(toCapabilityCommand({ state: 'ON' })).toEqual({ on_off: true });
    expect(toCapabilityCommand({ brightness: 127 })).toEqual({ brightness: 50 });
  });

  it('вливают плоское событие о мосте во вложенную модель', () => {
    const next = applyBridgeInfo(bridge, { channel: 25, coordinatorType: 'ember', permitJoin: true, permitJoinTimeout: 60 });
    expect(next?.network.channel).toBe(25);
    expect(next?.network.panId).toBe(6754);
    expect(next?.coordinator.type).toBe('ember');
    expect(next?.permitJoin).toBe(true);
  });
});

describe('ZigbeeDevices — права', () => {
  it('житель без system.admin не видит сопряжения, переименования и удаления, но управляет', async () => {
    useAuthStore.setState({
      status: 'authenticated',
      user: { id: 'u2', username: 'kid', displayName: 'Житель', roleIds: ['resident'], permissions: ['devices.control'] },
    });
    render(<ZigbeeDevices />);
    await screen.findByText('Лампа');

    expect(screen.queryByText('Режим сопряжения:')).not.toBeInTheDocument();
    expect(screen.queryByRole('button', { name: /Переименовать/i })).not.toBeInTheDocument();
    expect(screen.queryByRole('button', { name: /Удалить из сети/i })).not.toBeInTheDocument();
    expect(screen.getByRole('checkbox')).toBeInTheDocument();
  });
});
