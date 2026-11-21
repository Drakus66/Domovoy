// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

import { describe, it, expect, vi, afterEach, beforeEach } from 'vitest';
import { render, screen, fireEvent } from '../../test/utils';
import apiClient from '../../api/client';
import { useAuthStore } from '../../store/authStore';
import EsphomeBuilderCard from './EsphomeBuilderCard';
import { builderReachable, probeBuilder } from './esphomeBuilder';

const owner = {
  id: 'u1', username: 'owner', displayName: 'Хозяин', email: null,
  roleIds: ['admin'], permissions: ['system.admin'],
};
const resident = { ...owner, id: 'u2', username: 'kid', roleIds: ['resident'], permissions: ['devices.control'] };

describe('builderReachable', () => {
  it('is the home network (plain http to the house)', () => {
    expect(builderReachable({ protocol: 'http:' })).toBe(true);
  });

  it('is not the remote edge — it refuses /esphome', () => {
    expect(builderReachable({ protocol: 'https:' })).toBe(false);
  });
});

describe('probeBuilder', () => {
  afterEach(() => { vi.unstubAllGlobals(); });

  it('asks the builder behind the pass, on the same origin, without following the bounce to login', async () => {
    const fetchMock = vi.fn().mockResolvedValue({ ok: true });
    vi.stubGlobal('fetch', fetchMock);

    expect(await probeBuilder()).toBe(true);
    expect(fetchMock).toHaveBeenCalledWith(
      '/esphome/version', expect.objectContaining({ credentials: 'same-origin', redirect: 'manual' }));
  });

  it('treats a bounce (no pass) or a 502 (profile off) as "not available"', async () => {
    vi.stubGlobal('fetch', vi.fn().mockResolvedValue({ ok: false, type: 'opaqueredirect' }));
    expect(await probeBuilder()).toBe(false);
    vi.stubGlobal('fetch', vi.fn().mockRejectedValue(new TypeError('Failed to fetch')));
    expect(await probeBuilder()).toBe(false);
  });
});

describe('EsphomeBuilderCard', () => {
  let post: ReturnType<typeof vi.spyOn>;

  beforeEach(() => {
    post = vi.spyOn(apiClient, 'post').mockResolvedValue({ status: 204, data: undefined });
  });

  afterEach(() => {
    vi.unstubAllGlobals();
    post.mockRestore();
    useAuthStore.setState({ status: 'authenticated', user: null });
  });

  it('hands the owner a pass and links to the builder behind Domovoy', async () => {
    useAuthStore.setState({ status: 'authenticated', user: owner });
    vi.stubGlobal('fetch', vi.fn().mockResolvedValue({ ok: true }));
    render(<EsphomeBuilderCard />);

    const link = await screen.findByRole('link', { name: 'Открыть сборщик' });
    expect(link).toHaveAttribute('href', '/esphome/');
    expect(link).toHaveAttribute('target', '_blank');
    expect(post).toHaveBeenCalledWith('/api/firmware/builder/session');

    // The click renews the pass so a tab opened much later still gets in.
    fireEvent.click(link);
    expect(post).toHaveBeenCalledTimes(2);
  });

  it('does not offer the builder to anyone but the owner, and asks for no pass', () => {
    useAuthStore.setState({ status: 'authenticated', user: resident });
    render(<EsphomeBuilderCard />);

    expect(screen.getByText(/только хозяин/)).toBeInTheDocument();
    expect(screen.queryByRole('link', { name: 'Открыть сборщик' })).not.toBeInTheDocument();
    expect(post).not.toHaveBeenCalled();
  });

  it('explains how to enable it when it does not answer, and checks again on request', async () => {
    useAuthStore.setState({ status: 'authenticated', user: owner });
    const fetchMock = vi.fn().mockResolvedValue({ ok: false, status: 502 });
    vi.stubGlobal('fetch', fetchMock);
    render(<EsphomeBuilderCard />);

    expect(await screen.findByText(/COMPOSE_PROFILES=esphome/)).toBeInTheDocument();
    expect(screen.queryByRole('link', { name: 'Открыть сборщик' })).not.toBeInTheDocument();

    fireEvent.click(screen.getByRole('button', { name: 'Проверить снова' }));
    await screen.findByText(/COMPOSE_PROFILES=esphome/);
    expect(fetchMock).toHaveBeenCalledTimes(2);
  });
});
