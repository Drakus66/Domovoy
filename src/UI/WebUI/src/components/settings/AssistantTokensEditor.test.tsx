// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

import { describe, it, expect, vi, beforeEach } from 'vitest';
import { render, screen, waitFor, fireEvent, within } from '../../test/utils';
import AssistantTokensEditor from './AssistantTokensEditor';
import { assistantApi } from '../../api/assistant';
import { securityApi } from '../../api/security';

vi.mock('../../api/assistant', async (importOriginal) => {
  const original = await importOriginal<typeof import('../../api/assistant')>();
  return {
    ...original,
    assistantApi: {
      getStatus: vi.fn(),
      authorRule: vi.fn(),
      explain: vi.fn(),
      listTokens: vi.fn(),
      createToken: vi.fn(),
      revokeToken: vi.fn(),
    },
  };
});

vi.mock('../../api/security', () => ({
  securityApi: { getUsers: vi.fn() },
}));

const mocked = vi.mocked(assistantApi);
const mockedSecurity = vi.mocked(securityApi);

const phone = {
  id: 't1', name: 'Телефон', kind: 'remote', actsAs: 'owner', readOnly: false, maxRisk: 'owner',
  createdAt: '2026-11-12T08:00:00Z', lastUsedAt: null, revokedAt: null,
};

describe('AssistantTokensEditor', () => {
  beforeEach(() => {
    vi.clearAllMocks();
    mocked.listTokens.mockResolvedValue([phone]);
    mockedSecurity.getUsers.mockResolvedValue([
      { id: 'owner', displayName: 'Хозяин', roleIds: ['admin'], enabled: true, createdAt: '', updatedAt: '' },
    ]);
  });

  it('shows the connection address and the tokens on whose behalf they act', async () => {
    render(<AssistantTokensEditor />);

    expect(await screen.findByText('Телефон')).toBeInTheDocument();
    expect(screen.getByText(/\/mcp$/)).toBeInTheDocument();
    expect(await screen.findByText('Хозяин')).toBeInTheDocument();
    expect(screen.getByText('управление')).toBeInTheDocument();
  });

  it('issues a guest token held to ordinary things and shows the secret once', async () => {
    mocked.createToken.mockResolvedValue({
      token: { ...phone, id: 't2', name: 'Гостевой', actsAs: 'guest', maxRisk: 'free' },
      secret: 'dmv_secret-value',
    });

    render(<AssistantTokensEditor />);
    await screen.findByText('Телефон');

    fireEvent.click(screen.getByRole('button', { name: /Новый токен/i }));
    const dialog = await screen.findByRole('dialog');
    fireEvent.change(within(dialog).getByLabelText(/Название/i), { target: { value: 'Гостевой' } });
    // Read-only is the default; a guest token that may control is still capped at ordinary things.
    fireEvent.click(within(dialog).getByRole('checkbox'));
    fireEvent.click(within(dialog).getByRole('button', { name: /Выпустить/i }));

    await waitFor(() => expect(mocked.createToken).toHaveBeenCalledWith({
      name: 'Гостевой', actsAs: 'guest', readOnly: false, maxRisk: 'free',
    }));
    expect(await screen.findByTestId('assistant-secret')).toHaveTextContent('dmv_secret-value');

    fireEvent.click(screen.getByRole('button', { name: /Закрыть/i }));
    await waitFor(() => expect(screen.queryByTestId('assistant-secret')).not.toBeInTheDocument());
  });

  it('tells a non-owner that tokens are the owner’s business', async () => {
    mocked.listTokens.mockRejectedValue({ response: { status: 403 } });

    render(<AssistantTokensEditor />);

    expect(await screen.findByText(/только хозяин/i)).toBeInTheDocument();
  });
});
