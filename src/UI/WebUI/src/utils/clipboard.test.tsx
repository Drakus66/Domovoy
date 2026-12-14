// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

import { describe, it, expect, vi, afterEach } from 'vitest';
import { render, screen, fireEvent, waitFor } from '../test/utils';
import { useUIStore } from '../store/uiStore';
import { copyText } from './clipboard';
import CopyButton from '../components/common/CopyButton';

/** Подсказка «Скопировано» и баннер «не вышло» — для человека; здесь проверяем сам итог. */
const setSecure = (secure: boolean) =>
  Object.defineProperty(window, 'isSecureContext', { configurable: true, value: secure });

afterEach(() => {
  vi.restoreAllMocks();
  setSecure(true);
  // execCommand в jsdom отсутствует — убираем подставленный тестом.
  delete (document as unknown as Record<string, unknown>).execCommand;
});

describe('copyText', () => {
  it('в безопасном контексте пишет через navigator.clipboard', async () => {
    setSecure(true);
    const writeText = vi.fn(() => Promise.resolve());
    Object.defineProperty(navigator, 'clipboard', { configurable: true, value: { writeText } });

    expect(await copyText('secret')).toBe(true);
    expect(writeText).toHaveBeenCalledWith('secret');
  });

  it('по http в локальной сети копирует запасным путём (execCommand)', async () => {
    setSecure(false);
    const exec = vi.fn(() => true);
    (document as unknown as { execCommand: typeof exec }).execCommand = exec;

    expect(await copyText('secret')).toBe(true);
    expect(exec).toHaveBeenCalledWith('copy');
    expect(document.querySelector('textarea')).toBeNull(); // временное поле убрано
  });

  it('если не вышло никак — честно говорит об этом', async () => {
    setSecure(false);
    render(<CopyButton text="secret" label="Скопировать" />);
    fireEvent.click(screen.getByRole('button', { name: 'Скопировать' }));
    await waitFor(() => expect(useUIStore.getState().notifications.map((n) => n.message))
      .toContainEqual(expect.stringMatching(/выделите текст и скопируйте вручную/)));
  });
});
