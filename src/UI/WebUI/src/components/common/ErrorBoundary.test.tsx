// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

import { describe, it, expect, vi, beforeEach, afterEach } from 'vitest';
import { render, screen } from '@testing-library/react';
import ErrorBoundary from './ErrorBoundary';
import { isChunkLoadError } from './chunkError';

function Boom({ error }: { error: Error | null }): JSX.Element {
  if (error) throw error;
  return <div>страница в порядке</div>;
}

beforeEach(() => { vi.spyOn(console, 'error').mockImplementation(() => undefined); });
afterEach(() => { vi.restoreAllMocks(); });

describe('ErrorBoundary', () => {
  it('сбрасывает ошибку при смене resetKey (переход на другую страницу)', () => {
    const { rerender } = render(
      <ErrorBoundary resetKey="/broken"><Boom error={new Error('сломалось')} /></ErrorBoundary>,
    );
    expect(screen.getByText('сломалось')).toBeInTheDocument();

    rerender(<ErrorBoundary resetKey="/devices"><Boom error={null} /></ErrorBoundary>);
    expect(screen.getByText('страница в порядке')).toBeInTheDocument();
  });

  it('ошибка загрузки чанка после обновления предлагает перезагрузить страницу', () => {
    render(
      <ErrorBoundary>
        <Boom error={new TypeError('Failed to fetch dynamically imported module: /assets/Blocks-abc.js')} />
      </ErrorBoundary>,
    );
    expect(screen.getByText('Домовой обновился')).toBeInTheDocument();
    expect(screen.getByRole('button', { name: 'Перезагрузить страницу' })).toBeInTheDocument();
    expect(screen.queryByRole('button', { name: 'Попробовать снова' })).not.toBeInTheDocument();
  });

  it('распознаёт ошибки загрузки чанков разных браузеров', () => {
    expect(isChunkLoadError(new TypeError('Importing a module script failed.'))).toBe(true);
    expect(isChunkLoadError(new TypeError('error loading dynamically imported module'))).toBe(true);
    expect(isChunkLoadError(new Error('Cannot read properties of undefined'))).toBe(false);
  });
});
