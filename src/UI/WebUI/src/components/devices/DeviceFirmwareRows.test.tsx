// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

import { describe, it, expect, vi, beforeEach } from 'vitest';
import { render, screen, waitFor } from '../../test/utils';
import DeviceFirmwareRows from './DeviceFirmwareRows';
import { firmwareApi } from '../../api/firmware';
import { espHomeApi, type EspHomeApiBoard } from '../../api/espHomeApi';
import { useAuthStore } from '../../store/authStore';

vi.mock('../../api/firmware', () => ({
  firmwareApi: { listTargets: vi.fn(), forDevice: vi.fn() },
}));
vi.mock('../../api/espHomeApi', async (importOriginal) => ({
  ...await importOriginal<typeof import('../../api/espHomeApi')>(),
  espHomeApi: { get: vi.fn() },
}));

const mocked = vi.mocked(firmwareApi);
const boards = vi.mocked(espHomeApi);

const espTarget = {
  targetId: 'esphome:0635690000aa', adapterSource: 'EspHome', name: 'kitchen-relay', deviceIds: ['d1'],
  installedVersion: '2026.11.3', updateMethod: 'ota', sleepy: false, firstSeenAt: '', reportedAt: '',
};

const apiBoard = (over: Partial<EspHomeApiBoard>) => ({
  mac: '0635690000aa', foundBy: ['mdns'], encryption: 'key_set', adopted: true, hasKey: true, hasPendingKey: false,
  state: 'connected', firstSeenUtc: '', updatedUtc: '', ...over,
}) as EspHomeApiBoard;

describe('DeviceFirmwareRows', () => {
  beforeEach(() => { vi.clearAllMocks(); });

  it('names the shared board of a hub device and how it is updated', async () => {
    mocked.forDevice.mockResolvedValue({
      targetId: 'native:house-mega', adapterSource: 'DomovoyNative', name: 'house-mega',
      deviceIds: ['d1', 'd2', 'd3'], installedVersion: '2.2', updateMethod: 'manual', sleepy: false,
      firstSeenAt: '', reportedAt: '',
    });
    render(<DeviceFirmwareRows deviceId="d1" />);

    expect(await screen.findByText('2.2')).toBeInTheDocument();
    expect(screen.getByText('вручную, по кабелю')).toBeInTheDocument();
    expect(screen.getByText('«house-mega», на ней ещё 2 устройства')).toBeInTheDocument();
  });

  it('tells the owner which channel an ESPHome board speaks over', async () => {
    mocked.forDevice.mockResolvedValue(espTarget);
    boards.get.mockResolvedValue(apiBoard({}));
    render(<DeviceFirmwareRows deviceId="d1" />);
    expect(await screen.findByText('родной API, шифрование')).toBeInTheDocument();
    expect(boards.get).toHaveBeenCalledWith('0635690000aa');
  });

  it('says MQTT when the board has no API record, and that the API is down when it is adopted but silent', async () => {
    mocked.forDevice.mockResolvedValue(espTarget);
    boards.get.mockResolvedValueOnce(null);
    const { unmount } = render(<DeviceFirmwareRows deviceId="d1" />);
    expect(await screen.findByText('MQTT')).toBeInTheDocument();
    unmount();

    boards.get.mockResolvedValueOnce(apiBoard({ state: 'unreachable' }));
    render(<DeviceFirmwareRows deviceId="d1" />);
    expect(await screen.findByText('родной API — нет связи')).toBeInTheDocument();
  });

  it('shows no channel to a resident: the board records are the owner\'s', async () => {
    useAuthStore.setState({
      status: 'authenticated',
      user: { id: 'u2', username: 'kid', displayName: 'Житель', email: null, roleIds: ['resident'], permissions: ['devices.control'] },
    });
    mocked.forDevice.mockResolvedValue(espTarget);
    render(<DeviceFirmwareRows deviceId="d1" />);
    expect(await screen.findByText('2026.11.3')).toBeInTheDocument();
    expect(boards.get).not.toHaveBeenCalled();
    expect(screen.queryByText('Канал')).not.toBeInTheDocument();
  });

  it('renders nothing when no board was reported for the device', async () => {
    mocked.forDevice.mockResolvedValue(null);
    const { container } = render(<DeviceFirmwareRows deviceId="d9" />);
    await waitFor(() => expect(mocked.forDevice).toHaveBeenCalledWith('d9'));
    expect(container.textContent).toBe('');
  });
});
