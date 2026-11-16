// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

import { describe, it, expect, vi, beforeEach } from 'vitest';
import { render, screen, waitFor } from '../../test/utils';
import DeviceFirmwareRows from './DeviceFirmwareRows';
import { firmwareApi } from '../../api/firmware';

vi.mock('../../api/firmware', () => ({
  firmwareApi: { listTargets: vi.fn(), forDevice: vi.fn() },
}));

const mocked = vi.mocked(firmwareApi);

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

  it('renders nothing when no board was reported for the device', async () => {
    mocked.forDevice.mockResolvedValue(null);
    const { container } = render(<DeviceFirmwareRows deviceId="d9" />);
    await waitFor(() => expect(mocked.forDevice).toHaveBeenCalledWith('d9'));
    expect(container.textContent).toBe('');
  });
});
