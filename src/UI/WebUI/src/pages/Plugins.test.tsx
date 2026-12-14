// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

import { describe, it, expect, vi, beforeEach } from 'vitest';
import { render, screen, waitFor, fireEvent, act } from '../test/utils';
import Plugins from './Plugins';
import { pluginsApi, Plugin } from '../api/plugins';
import { useAuthStore } from '../store/authStore';

vi.mock('../api/plugins', async (importOriginal) => ({
  ...(await importOriginal<typeof import('../api/plugins')>()),
  pluginsApi: {
    getPlugins: vi.fn(),
    start: vi.fn(),
    stop: vi.fn(),
    install: vi.fn(),
    uninstall: vi.fn(),
  },
}));

const api = vi.mocked(pluginsApi);

const running: Plugin = {
  id: 'p1', name: 'Shelly', version: '1.0', kind: 'adapter', providedCapabilities: [],
  resources: { cpuCores: 1, memoryMb: 64, gpu: false, internet: false },
  autoStart: true, status: 'Running', restartCount: 0, hasSettings: false,
};

beforeEach(() => {
  vi.clearAllMocks();
  api.getPlugins.mockResolvedValue({
    host: { cpuCores: 4, memoryMb: 4096, gpu: false, internet: true }, plugins: [running],
  });
});

describe('Plugins', () => {
  it('ошибка действия не стирается очередным опросом', async () => {
    vi.useFakeTimers({ shouldAdvanceTime: true });
    try {
      api.stop.mockRejectedValue(new Error('boom'));
      render(<Plugins />);
      fireEvent.click(await screen.findByRole('button', { name: /Остановить/ }));
      expect(await screen.findByText('Не удалось остановить Shelly.')).toBeInTheDocument();

      await act(async () => { await vi.advanceTimersByTimeAsync(11_000); });
      await waitFor(() => expect(api.getPlugins.mock.calls.length).toBeGreaterThanOrEqual(3));
      expect(screen.getByText('Не удалось остановить Shelly.')).toBeInTheDocument();
    } finally {
      vi.useRealTimers();
    }
  });

  it('без права plugins.manage установка и управление выключены', async () => {
    useAuthStore.setState({
      status: 'authenticated',
      user: { id: 'u2', username: 'kid', displayName: 'Житель', roleIds: ['resident'], permissions: ['devices.control'] },
    });
    render(<Plugins />);
    expect(await screen.findByRole('button', { name: /Остановить/ })).toBeDisabled();
    expect(screen.getByRole('button', { name: /Установить плагин/ })).toBeDisabled();
  });
});
