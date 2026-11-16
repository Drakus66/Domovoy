// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

import { describe, it, expect, vi, afterEach } from 'vitest';
import { render, screen, fireEvent } from '../../test/utils';
import EsphomeBuilderCard from './EsphomeBuilderCard';
import { builderUrl, probeBuilder } from './esphomeBuilder';

describe('builderUrl', () => {
  it('points at the builder port on the host the WebUI came from', () => {
    expect(builderUrl({ protocol: 'http:', hostname: '192.168.1.10' })).toBe('http://192.168.1.10:6052/');
  });

  it('gives no address over https — the remote edge never reaches the builder', () => {
    expect(builderUrl({ protocol: 'https:', hostname: 'home.example.org' })).toBeNull();
  });
});

describe('probeBuilder', () => {
  afterEach(() => { vi.unstubAllGlobals(); });

  it('asks without CORS and treats any answer as "up"', async () => {
    const fetchMock = vi.fn().mockResolvedValue({ type: 'opaque' });
    vi.stubGlobal('fetch', fetchMock);

    expect(await probeBuilder('http://host:6052/')).toBe(true);
    expect(fetchMock).toHaveBeenCalledWith(
      'http://host:6052/version', expect.objectContaining({ mode: 'no-cors' }));
  });

  it('treats a network error as "down"', async () => {
    vi.stubGlobal('fetch', vi.fn().mockRejectedValue(new TypeError('Failed to fetch')));
    expect(await probeBuilder('http://host:6052/')).toBe(false);
  });
});

describe('EsphomeBuilderCard', () => {
  afterEach(() => { vi.unstubAllGlobals(); });

  it('offers to open the builder when it answers', async () => {
    vi.stubGlobal('fetch', vi.fn().mockResolvedValue({ type: 'opaque' }));
    render(<EsphomeBuilderCard />);

    const link = await screen.findByRole('link', { name: 'Открыть сборщик' });
    expect(link).toHaveAttribute('href', `http://${window.location.hostname}:6052/`);
    expect(link).toHaveAttribute('target', '_blank');
  });

  it('explains how to enable it when it does not, and checks again on request', async () => {
    const fetchMock = vi.fn().mockRejectedValue(new TypeError('Failed to fetch'));
    vi.stubGlobal('fetch', fetchMock);
    render(<EsphomeBuilderCard />);

    expect(await screen.findByText(/COMPOSE_PROFILES=esphome/)).toBeInTheDocument();
    expect(screen.queryByRole('link', { name: 'Открыть сборщик' })).not.toBeInTheDocument();

    fireEvent.click(screen.getByRole('button', { name: 'Проверить снова' }));
    await screen.findByText(/COMPOSE_PROFILES=esphome/);
    expect(fetchMock).toHaveBeenCalledTimes(2);
  });
});
