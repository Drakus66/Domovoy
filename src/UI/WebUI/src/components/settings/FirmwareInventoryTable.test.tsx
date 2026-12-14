// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

import { describe, it, expect, vi, beforeEach } from 'vitest';
import { render, screen, fireEvent } from '../../test/utils';
import FirmwareInventoryTable from './FirmwareInventoryTable';
import { firmwareApi, type FirmwareTarget } from '../../api/firmware';
import {
  firmwareHardwareLabel, firmwareMethodLabel, firmwareVersionLabel,
} from '../devices/firmwareLabels';

vi.mock('../../api/firmware', () => ({
  firmwareApi: { listTargets: vi.fn(), forDevice: vi.fn() },
}));

const mocked = vi.mocked(firmwareApi);

const esp: FirmwareTarget = {
  targetId: 'esphome:a0b1c2d3e4f5', adapterSource: 'EspHome', name: 'Котельная', deviceIds: ['d1'],
  chipFamily: 'ESP32', board: 'esp32dev', installedVersion: '1.4.0', frameworkVersion: '2026.10.2',
  address: '192.168.1.40', updateMethod: 'ota', sleepy: false,
  firstSeenAt: '2026-11-16T08:00:00Z', reportedAt: '2026-11-16T09:00:00Z',
};

const mega: FirmwareTarget = {
  targetId: 'native:house-mega', adapterSource: 'DomovoyNative', name: 'house-mega',
  deviceIds: Array.from({ length: 17 }, (_, i) => `m${i}`), chipFamily: null, board: null,
  installedVersion: '2.2', frameworkVersion: null, address: null, updateMethod: 'manual', sleepy: false,
  firstSeenAt: '2026-11-16T08:00:00Z', reportedAt: '2026-11-16T09:00:00Z',
};

const t = (key: string, o?: Record<string, unknown>) => (key === 'firmware.sleepy' ? 'спит' : String(o?.defaultValue ?? key));

describe('firmware labels', () => {
  it('shows the project version with the ESPHome release under it', () => {
    expect(firmwareVersionLabel(esp)).toBe('1.4.0 (ESPHome 2026.10.2)');
    expect(firmwareVersionLabel({ ...esp, frameworkVersion: null })).toBe('1.4.0');
    expect(firmwareVersionLabel({ ...esp, installedVersion: null })).toBeNull();
    expect(firmwareVersionLabel({ ...esp, frameworkVersion: null, availableVersion: '1.5.0' })).toBe('1.4.0 → 1.5.0');
  });

  it('joins chip and board, whichever is known', () => {
    expect(firmwareHardwareLabel(esp)).toBe('ESP32 · esp32dev');
    expect(firmwareHardwareLabel(mega)).toBeNull();
  });

  it('says a sleeping board is updated when it wakes', () => {
    expect(firmwareMethodLabel({ ...esp, sleepy: true }, t)).toBe('ota, спит');
  });
});

describe('FirmwareInventoryTable', () => {
  beforeEach(() => { vi.clearAllMocks(); });

  it('lists every board with its version, address and update method', async () => {
    mocked.listTargets.mockResolvedValue([esp, mega]);
    render(<FirmwareInventoryTable />);

    expect(await screen.findByText('Котельная')).toBeInTheDocument();
    expect(screen.getByText('1.4.0 (ESPHome 2026.10.2)')).toBeInTheDocument();
    expect(screen.getByText('192.168.1.40')).toBeInTheDocument();
    expect(screen.getByText('по воздуху')).toBeInTheDocument();
    // The house Mega is one board for all its devices, updated by hand.
    expect(screen.getByText('house-mega')).toBeInTheDocument();
    expect(screen.getByText('17')).toBeInTheDocument();
    expect(screen.getByText('вручную, по кабелю')).toBeInTheDocument();
  });

  it('explains an empty inventory', async () => {
    mocked.listTargets.mockResolvedValue([]);
    render(<FirmwareInventoryTable />);
    expect(await screen.findByText(/ни одна плата не сообщила/)).toBeInTheDocument();
  });

  it('offers a retry after a failed load', async () => {
    mocked.listTargets.mockRejectedValueOnce(new Error('down')).mockResolvedValueOnce([esp]);
    render(<FirmwareInventoryTable />);

    fireEvent.click(await screen.findByRole('button', { name: 'Повторить' }));
    expect(await screen.findByText('Котельная')).toBeInTheDocument();
  });
});
