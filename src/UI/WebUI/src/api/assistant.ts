// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

import apiClient from './client';

/** Assistant capability status (matches AutomationService AssistantStatus, Epic 2H). */
export interface AssistantStatus {
  available: boolean;
  provider: string;
  capabilities: string[];
}

/**
 * Client for the natural-language assistant extension point (Epic 2H). The capability is a stub behind a
 * feature flag — a real backend plugs into the same endpoints later. The UI reads `status` to decide whether
 * to offer authoring/explaining affordances at all.
 */
/** Risk class a token may reach (assistant phase 1). */
export type RiskClass = 'free' | 'confirm' | 'owner';

/** An assistant token as the house shows it — never the secret (matches Contracts AssistantToken). */
export interface AssistantToken {
  id: string;
  name: string;
  kind: string;
  /** 'guest' or a user id. */
  actsAs: string;
  readOnly: boolean;
  maxRisk: RiskClass | string;
  createdBy?: string | null;
  createdAt: string;
  lastUsedAt?: string | null;
  revokedAt?: string | null;
}

export interface AssistantTokenCreateRequest {
  name: string;
  actsAs: string;
  readOnly: boolean;
  maxRisk: RiskClass;
}

/** The creation answer: the only time the secret is ever shown. */
export interface AssistantTokenCreated {
  token: AssistantToken;
  secret: string;
}

/** Path of the house tools (MCP, Streamable HTTP), served next to the UI. */
export const MCP_PATH = '/mcp';

export const assistantApi = {
  getStatus: (): Promise<AssistantStatus> =>
    apiClient.get<AssistantStatus>('/api/assistant/status').then((r) => r.data),

  // --- tokens of the house tools (assistant phase 1; owner only) ---
  listTokens: (): Promise<AssistantToken[]> =>
    apiClient.get<AssistantToken[]>('/api/assistant/tokens').then((r) => r.data),

  createToken: (req: AssistantTokenCreateRequest): Promise<AssistantTokenCreated> =>
    apiClient.post<AssistantTokenCreated>('/api/assistant/tokens', req).then((r) => r.data),

  revokeToken: (id: string): Promise<void> =>
    apiClient.delete(`/api/assistant/tokens/${encodeURIComponent(id)}`).then(() => undefined),
};
