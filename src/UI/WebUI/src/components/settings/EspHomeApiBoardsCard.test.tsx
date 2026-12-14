// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

import { describe, it, expect, vi, beforeEach } from 'vitest';
import { render, screen, fireEvent, waitFor, within } from '../../test/utils';
import { AxiosError, AxiosHeaders } from 'axios';
import EspHomeApiBoardsCard from './EspHomeApiBoardsCard';
import { espHomeApi, boardEndpoint, formatMac, macOfFirmwareTarget, type EspHomeApiBoard } from '../../api/espHomeApi';
import { confirmAction } from '../../store/confirmStore';
import { useAuthStore } from '../../store/authStore';

vi.mock('../../api/espHomeApi', async (importOriginal) => {
  const actual = await importOriginal<typeof import('../../api/espHomeApi')>();
  return {
    ...actual,
    espHomeApi: {
      list: vi.fn(), get: vi.fn(), connect: vi.fn(), disconnect: vi.fn(), setAddress: vi.fn(), setKey: vi.fn(),
      revealKey: vi.fn(), forget: vi.fn(), listProbes: vi.fn(), addProbe: vi.fn(), deleteProbe: vi.fn(),
    },
  };
});
vi.mock('../../store/confirmStore', () => ({ confirmAction: vi.fn() }));

const api = vi.mocked(espHomeApi);
const confirm = vi.mocked(confirmAction);

const board = (over: Partial<EspHomeApiBoard>): EspHomeApiBoard => ({
  mac: '0635690000aa', name: 'kitchen-relay', friendlyName: 'Реле кухни', address: '192.168.1.40', port: 6053,
  manualAddress: null, manualPort: null, foundBy: ['mdns'], encryption: 'zero_psk', adopted: false, hasKey: false,
  keySource: null, hasPendingKey: false, state: 'found', lastError: null, apiVersion: null, outgoingSupported: null,
  esphomeVersion: null, firstSeenUtc: '2026-12-14T08:00:00Z', lastSeenUtc: null, updatedUtc: '2026-12-14T08:00:00Z',
  ...over,
});

const badRequest = () => new AxiosError('bad', 'ERR_BAD_REQUEST', undefined, undefined, {
  status: 400, statusText: 'Bad Request', data: { error: 'key must be base64' }, headers: {},
  config: { headers: new AxiosHeaders() },
});

describe('espHomeApi helpers', () => {
  it('prints the MAC as on the board and the address without the default port', () => {
    expect(formatMac('0635690000aa')).toBe('06:35:69:00:00:aa');
    expect(boardEndpoint(board({}))).toBe('192.168.1.40');
    expect(boardEndpoint(board({ manualAddress: '10.0.0.5', manualPort: 7000 }))).toBe('10.0.0.5:7000');
    expect(boardEndpoint(board({ address: null }))).toBeNull();
  });

  it('knows the MAC only behind an ESPHome firmware target', () => {
    expect(macOfFirmwareTarget('esphome:0635690000aa')).toBe('0635690000aa');
    expect(macOfFirmwareTarget('native:house-mega')).toBeNull();
  });
});

describe('EspHomeApiBoardsCard', () => {
  beforeEach(() => {
    vi.clearAllMocks();
    api.listProbes.mockResolvedValue([]);
    api.connect.mockResolvedValue();
  });

  it('connects a ready-made board: the house gives it a key', async () => {
    api.list.mockResolvedValue([board({})]);
    render(<EspHomeApiBoardsCard />);

    expect(await screen.findByText('Реле кухни')).toBeInTheDocument();
    expect(screen.getByText('06:35:69:00:00:aa')).toBeInTheDocument();
    expect(screen.getByText('ждёт ключ')).toBeInTheDocument();
    expect(screen.getByText(/Домовой выдаст плате свой ключ/)).toBeInTheDocument();

    fireEvent.click(screen.getByRole('button', { name: 'Подключить' }));
    await waitFor(() => expect(api.connect).toHaveBeenCalledWith('0635690000aa'));
  });

  it('asks for the YAML key and says plainly when it is not a key', async () => {
    api.list.mockResolvedValue([board({ encryption: 'key_set', adopted: true, state: 'needs_key' })]);
    api.setKey.mockRejectedValueOnce(badRequest()).mockResolvedValueOnce();
    render(<EspHomeApiBoardsCard />);

    fireEvent.click(await screen.findByRole('button', { name: 'Ввести ключ' }));
    const dialog = await screen.findByRole('dialog');
    fireEvent.change(within(dialog).getByLabelText('Ключ шифрования'), { target: { value: ' not-a-key ' } });
    fireEvent.click(within(dialog).getByRole('button', { name: 'Подключить с этим ключом' }));
    expect(await within(dialog).findByText(/Это не ключ ESPHome/)).toBeInTheDocument();
    expect(api.setKey).toHaveBeenCalledWith('0635690000aa', 'not-a-key');

    fireEvent.click(within(dialog).getByRole('button', { name: 'Подключить с этим ключом' }));
    await waitFor(() => expect(screen.queryByRole('dialog')).not.toBeInTheDocument());
  });

  it('explains a board without encryption and offers no connect', async () => {
    api.list.mockResolvedValue([board({ encryption: 'none' })]);
    render(<EspHomeApiBoardsCard />);

    expect(await screen.findByText(/api: encryption: \{\}/)).toBeInTheDocument();
    expect(screen.queryByRole('button', { name: 'Подключить' })).not.toBeInTheDocument();
  });

  it('adds a board by address and shows the probe until Connectivity answers', async () => {
    api.list.mockResolvedValue([]);
    api.addProbe.mockResolvedValue({ id: 'p1', address: '192.168.1.50', port: 6053, requestedUtc: '' });
    render(<EspHomeApiBoardsCard />);

    expect(await screen.findByText(/Плат с родным API пока не найдено/)).toBeInTheDocument();
    api.listProbes.mockResolvedValue([
      { id: 'p1', address: '192.168.1.50', port: 6053, requestedUtc: '', lastError: 'connection refused', failedUtc: '' },
    ]);
    fireEvent.click(screen.getByRole('button', { name: 'Добавить по адресу' }));
    const dialog = await screen.findByRole('dialog');
    fireEvent.change(within(dialog).getByLabelText('IP-адрес или имя'), { target: { value: '192.168.1.50' } });
    fireEvent.click(within(dialog).getByRole('button', { name: 'Проверить' }));

    await waitFor(() => expect(api.addProbe).toHaveBeenCalledWith('192.168.1.50', 6053));
    expect(await screen.findByText('connection refused')).toBeInTheDocument();
    api.deleteProbe.mockResolvedValue();
    fireEvent.click(screen.getByRole('button', { name: 'Убрать' }));
    await waitFor(() => expect(api.deleteProbe).toHaveBeenCalledWith('p1'));
  });

  it('shows the key only after a confirmation, with the YAML to keep it', async () => {
    api.list.mockResolvedValue([board({ adopted: true, state: 'connected', hasKey: true, keySource: 'provisioned' })]);
    api.revealKey.mockResolvedValue({ mac: '0635690000aa', key: 'AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA=', keySource: 'provisioned' });
    confirm.mockResolvedValueOnce(false).mockResolvedValueOnce(true);
    render(<EspHomeApiBoardsCard />);

    const more = await screen.findByRole('button', { name: 'Действия с платой «Реле кухни»' });
    fireEvent.click(more);
    fireEvent.click(await screen.findByRole('menuitem', { name: 'Показать ключ' }));
    await waitFor(() => expect(confirm).toHaveBeenCalledTimes(1));
    expect(api.revealKey).not.toHaveBeenCalled();

    fireEvent.click(more);
    fireEvent.click(await screen.findByRole('menuitem', { name: 'Показать ключ' }));
    const dialog = await screen.findByRole('dialog');
    expect(within(dialog).getByText('AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA=')).toBeInTheDocument();
    expect(within(dialog).getByText(/encryption:/)).toBeInTheDocument();
  });

  it('warns before forgetting a board whose key the house gave', async () => {
    api.list.mockResolvedValue([board({ adopted: true, state: 'connected', hasKey: true, keySource: 'provisioned' })]);
    confirm.mockResolvedValue(true);
    api.forget.mockResolvedValue();
    render(<EspHomeApiBoardsCard />);

    fireEvent.click(await screen.findByRole('button', { name: 'Действия с платой «Реле кухни»' }));
    fireEvent.click(await screen.findByRole('menuitem', { name: 'Забыть' }));
    await waitFor(() => expect(api.forget).toHaveBeenCalledWith('0635690000aa'));
    expect(confirm.mock.calls[0][0].message).toMatch(/Ключ ей выдал Домовой/);
  });

  it('is the owner\'s: a resident sees why and nothing is requested', async () => {
    useAuthStore.setState({
      status: 'authenticated',
      user: { id: 'u2', username: 'kid', displayName: 'Житель', email: null, roleIds: ['resident'], permissions: ['devices.control'] },
    });
    render(<EspHomeApiBoardsCard />);

    expect(await screen.findByText(/управляет только хозяин/)).toBeInTheDocument();
    expect(api.list).not.toHaveBeenCalled();
  });
});
