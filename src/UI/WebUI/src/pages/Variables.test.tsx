// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

import { describe, it, expect, vi, beforeEach } from 'vitest';
import { render, screen, waitFor, fireEvent, within } from '../test/utils';
import Variables from './Variables';
import { variablesApi, GlobalVariable } from '../api/variables';

vi.mock('../api/variables', async (importOriginal) => ({
  ...(await importOriginal<typeof import('../api/variables')>()),
  variablesApi: {
    getVariables: vi.fn(),
    getVariable: vi.fn(),
    createVariable: vi.fn(),
    updateVariable: vi.fn(),
    setValue: vi.fn(),
    deleteVariable: vi.fn(),
  },
}));

const mocked = vi.mocked(variablesApi);

const counter: GlobalVariable = {
  id: 'v1', name: 'away_counter', type: 'Number', description: 'times gone Away today',
  value: 3, createdAt: '2026-07-20T00:00:00Z', updatedAt: '2026-07-20T00:00:00Z',
};

beforeEach(() => { vi.clearAllMocks(); });

describe('Variables page (Epic 3E)', () => {
  it('shows the empty state when there are no variables', async () => {
    mocked.getVariables.mockResolvedValue([]);
    render(<Variables />);
    await waitFor(() => expect(screen.getByText(/Переменных пока нет/)).toBeInTheDocument());
  });

  it('lists a variable with its type chip, current value and description', async () => {
    mocked.getVariables.mockResolvedValue([counter]);
    render(<Variables />);
    await waitFor(() => expect(screen.getByText('away_counter')).toBeInTheDocument());
    expect(screen.getByText('Число')).toBeInTheDocument();     // type chip
    expect(screen.getByText('3')).toBeInTheDocument();          // current value chip
    expect(screen.getByText('times gone Away today')).toBeInTheDocument();
  });

  it('creates a new variable through the dialog', async () => {
    mocked.getVariables.mockResolvedValue([]);
    mocked.createVariable.mockResolvedValue(counter);
    render(<Variables />);
    await waitFor(() => expect(screen.getByText(/Переменных пока нет/)).toBeInTheDocument());

    fireEvent.click(screen.getByText('Новая переменная'));
    fireEvent.change(screen.getByLabelText(/Название/), { target: { value: 'boost' } });
    fireEvent.click(screen.getByText('Создать'));

    await waitFor(() => expect(mocked.createVariable).toHaveBeenCalledWith(
      expect.objectContaining({ name: 'boost', type: 'Number' }),
    ));
  });

  it('does not allow creating a variable with a blank name', async () => {
    mocked.getVariables.mockResolvedValue([]);
    render(<Variables />);
    await waitFor(() => expect(screen.getByText(/Переменных пока нет/)).toBeInTheDocument());

    fireEvent.click(screen.getByText('Новая переменная'));
    // name left blank → the Create button is disabled
    expect(screen.getByText('Создать').closest('button')).toBeDisabled();
  });

  it('правка имени не откатывает значение, изменённое правилом, пока диалог был открыт', async () => {
    mocked.getVariables.mockResolvedValue([counter]);
    // Пока диалог открыт, правило увеличило счётчик до 7.
    mocked.getVariable.mockResolvedValue({ ...counter, value: 7 });
    mocked.updateVariable.mockResolvedValue();
    render(<Variables />);
    await waitFor(() => expect(screen.getByText('away_counter')).toBeInTheDocument());

    fireEvent.click(screen.getByRole('button', { name: 'Изменить' }));
    fireEvent.change(screen.getByLabelText(/Название/), { target: { value: 'away_total' } });
    fireEvent.click(screen.getByText('Сохранить'));

    await waitFor(() => expect(mocked.updateVariable).toHaveBeenCalledWith(
      'v1', expect.objectContaining({ name: 'away_total', value: 7 }),
    ));
    expect(mocked.setValue).not.toHaveBeenCalled();
  });

  it('изменённое пользователем значение уходит value-only запросом', async () => {
    mocked.getVariables.mockResolvedValue([counter]);
    mocked.getVariable.mockResolvedValue({ ...counter, value: 7 });
    mocked.updateVariable.mockResolvedValue();
    mocked.setValue.mockResolvedValue();
    render(<Variables />);
    await waitFor(() => expect(screen.getByText('away_counter')).toBeInTheDocument());

    fireEvent.click(screen.getByRole('button', { name: 'Изменить' }));
    fireEvent.change(screen.getByLabelText(/Текущее значение/), { target: { value: '10' } });
    fireEvent.click(screen.getByText('Сохранить'));

    await waitFor(() => expect(mocked.setValue).toHaveBeenCalledWith('v1', 10));
    expect(mocked.updateVariable).toHaveBeenCalledWith('v1', expect.objectContaining({ value: 7 }));
  });

  it('двойной клик по «Создать» даёт один POST, ошибка видна внутри диалога', async () => {
    mocked.getVariables.mockResolvedValue([]);
    let reject!: (e: unknown) => void;
    mocked.createVariable.mockImplementation(() => new Promise((_, r) => { reject = r; }));
    render(<Variables />);
    await waitFor(() => expect(screen.getByText(/Переменных пока нет/)).toBeInTheDocument());

    fireEvent.click(screen.getByText('Новая переменная'));
    fireEvent.change(screen.getByLabelText(/Название/), { target: { value: 'boost' } });
    fireEvent.click(screen.getByText('Создать'));
    fireEvent.click(screen.getByText('Создать'));
    expect(mocked.createVariable).toHaveBeenCalledTimes(1);

    reject(Object.assign(new Error('Forbidden'), { isAxiosError: true, response: { status: 403 } }));
    const dialog = await screen.findByRole('dialog');
    expect(await within(dialog).findByText('Недостаточно прав для этого действия')).toBeInTheDocument();
  });
});

