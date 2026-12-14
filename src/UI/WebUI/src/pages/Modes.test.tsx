// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

import { describe, it, expect, beforeEach } from 'vitest';
import { http, HttpResponse } from 'msw';
import { render, screen, waitFor, fireEvent, within } from '../test/utils';
import { server } from '../test/setup';
import Modes from './Modes';
import ModesTile from '../components/dashboard/items/ModesTile';
import { homeMode } from '../store/liveData';

let current = 'Home';

beforeEach(() => {
  current = 'Home';
  server.use(
    http.get('*/api/mode', () => HttpResponse.json({ mode: current, source: 'user', updatedAt: '' })),
    http.get('*/api/mode/options', () => HttpResponse.json(['Home', 'Away', 'Night', 'Vacation'])),
    http.put('*/api/mode', async ({ request }) => {
      current = ((await request.json()) as { mode: string }).mode;
      return HttpResponse.json({ mode: current, source: 'user', updatedAt: '' });
    }),
    http.get('*/api/events', () => HttpResponse.json([])),
    http.get('*/api/capability-devices', () => HttpResponse.json([])),
  );
});

describe('Modes', () => {
  it('переключение на странице сразу видно плитке режимов (общий ресурс, а не две копии)', async () => {
    render(<><Modes /><div data-testid="tile"><ModesTile /></div></>);
    const tile = screen.getByTestId('tile');
    await waitFor(() => expect(within(tile).getByRole('button', { name: /Дома/ })).toHaveClass('MuiChip-filled'));

    fireEvent.click(screen.getAllByText('Ночь')[0]);

    await waitFor(() => expect(homeMode.peek()?.mode).toBe('Night'));
    await waitFor(() => expect(within(tile).getByRole('button', { name: /Ночь/ })).toHaveClass('MuiChip-filled'));
  });

  it('отказ сервера возвращает прежний режим и объясняет причину', async () => {
    server.use(http.put('*/api/mode', () => new HttpResponse(null, { status: 403 })));
    render(<Modes />);
    await waitFor(() => expect(homeMode.peek()?.mode).toBe('Home'));

    fireEvent.click(screen.getAllByText('Ночь')[0]);

    expect(await screen.findByText('Недостаточно прав для этого действия')).toBeInTheDocument();
    await waitFor(() => expect(homeMode.peek()?.mode).toBe('Home'));
  });
});
