// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

import { describe, it, expect, vi, beforeEach } from 'vitest';
import { render, screen, waitFor } from '../../test/utils';
import PluginLogDialog from './PluginLogDialog';
import { pluginsApi } from '../../api/plugins';

vi.mock('../../api/plugins', () => ({
  pluginsApi: {
    getLogs: vi.fn(),
  },
}));

const mockedApi = vi.mocked(pluginsApi);

const records = [
  {
    seq: 1, timestamp: '2026-12-13T10:00:00Z', level: 'Information', message: 'Запущен (pid 42)',
    stream: 'supervisor', exception: null, category: null,
  },
  {
    seq: 2, timestamp: '2026-12-13T10:00:01Z', level: 'Error', message: 'Could not reach TomTom',
    stream: 'stdout', exception: 'System.Net.Http.HttpRequestException: Name or service not known',
    category: 'CommutePlanner',
  },
];

describe('PluginLogDialog', () => {
  beforeEach(() => {
    vi.clearAllMocks();
  });

  it('shows the captured records with their level, source and trace', async () => {
    mockedApi.getLogs.mockResolvedValue({ records, lastSeq: 2 });

    render(<PluginLogDialog open pluginId="commute-planner" pluginName="Commute" onClose={() => {}} />);

    await waitFor(() => expect(mockedApi.getLogs).toHaveBeenCalledWith('commute-planner', 0));
    expect(await screen.findByText('Could not reach TomTom')).toBeInTheDocument();
    expect(screen.getByText('Запущен (pid 42)')).toBeInTheDocument();
    expect(screen.getByText('ERR')).toBeInTheDocument();
    expect(screen.getByText(/HttpRequestException/)).toBeInTheDocument();
  });

  it('says so when the plugin has written nothing yet', async () => {
    mockedApi.getLogs.mockResolvedValue({ records: [], lastSeq: 0 });

    render(<PluginLogDialog open pluginId="shelly" pluginName="Shelly" onClose={() => {}} />);

    expect(await screen.findByText(/ничего не написал|has not written anything/)).toBeInTheDocument();
  });

  it('asks only for news on the next poll', async () => {
    vi.useFakeTimers({ shouldAdvanceTime: true });
    try {
      mockedApi.getLogs.mockResolvedValueOnce({ records, lastSeq: 2 })
        .mockResolvedValue({ records: [], lastSeq: 2 });

      render(<PluginLogDialog open pluginId="commute-planner" pluginName="Commute" onClose={() => {}} />);
      await screen.findByText('Could not reach TomTom');

      await vi.advanceTimersByTimeAsync(2100);
      await waitFor(() => expect(mockedApi.getLogs).toHaveBeenLastCalledWith('commute-planner', 2));
    } finally {
      vi.useRealTimers();
    }
  });

  it('starts over when the buffer is a new one, even past the old seq', async () => {
    vi.useFakeTimers({ shouldAdvanceTime: true });
    try {
      // The supervisor restarted and the plugin has already written more than the dialog had seen.
      const fresh = { ...records[0], seq: 7, message: 'Новый запуск' };
      mockedApi.getLogs
        .mockResolvedValueOnce({ records, lastSeq: 2, epoch: 'a' })
        .mockResolvedValueOnce({ records: [{ ...fresh, seq: 3, message: 'хвост нового буфера' }], lastSeq: 7, epoch: 'b' })
        .mockResolvedValue({ records: [fresh], lastSeq: 7, epoch: 'b' });

      render(<PluginLogDialog open pluginId="commute-planner" pluginName="Commute" onClose={() => {}} />);
      await screen.findByText('Could not reach TomTom');

      await vi.advanceTimersByTimeAsync(2100);
      await waitFor(() => expect(screen.queryByText('Could not reach TomTom')).not.toBeInTheDocument());
      expect(screen.queryByText('хвост нового буфера')).not.toBeInTheDocument();

      await vi.advanceTimersByTimeAsync(2100);
      await waitFor(() => expect(mockedApi.getLogs).toHaveBeenLastCalledWith('commute-planner', 0));
      expect(await screen.findByText('Новый запуск')).toBeInTheDocument();
    } finally {
      vi.useRealTimers();
    }
  });

  it('does not ask again while an answer is still on its way', async () => {
    vi.useFakeTimers({ shouldAdvanceTime: true });
    try {
      mockedApi.getLogs.mockReturnValue(new Promise(() => {}));

      render(<PluginLogDialog open pluginId="commute-planner" pluginName="Commute" onClose={() => {}} />);
      await waitFor(() => expect(mockedApi.getLogs).toHaveBeenCalledTimes(1));

      await vi.advanceTimersByTimeAsync(6500);
      expect(mockedApi.getLogs).toHaveBeenCalledTimes(1);
    } finally {
      vi.useRealTimers();
    }
  });
});
