// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

import apiClient from './client';

/** Who may control a zone (assistant phase 1). Absent on a zone = inherited from its parent. */
export interface ZoneAccess {
  allowGuests: boolean;
  /** 'all' residents with the control right, or only 'selected' ones (userIds). */
  residents: 'all' | 'selected';
  userIds: string[];
}

/** Area/zone of the home and grounds (matches DbGateway Zone model, roadmap P0-3). */
export interface Zone {
  id: string;
  name: string;
  description?: string | null;
  parentZoneId?: string | null;
  kind?: string | null;
  order: number;
  access?: ZoneAccess | null;
  createdAt: string;
  updatedAt: string;
}

/** Create/update payload (id is server/route assigned). */
export interface ZoneInput {
  name: string;
  description?: string | null;
  parentZoneId?: string | null;
  kind?: string | null;
  order?: number;
}

export const zonesApi = {
  getZones: (): Promise<Zone[]> =>
    apiClient.get<Zone[]>('/api/zones').then((r) => r.data),

  createZone: (input: ZoneInput): Promise<Zone> =>
    apiClient.post<Zone>('/api/zones', input).then((r) => r.data),

  updateZone: (id: string, input: ZoneInput): Promise<void> =>
    apiClient.put(`/api/zones/${encodeURIComponent(id)}`, input).then(() => undefined),

  deleteZone: (id: string): Promise<void> =>
    apiClient.delete(`/api/zones/${encodeURIComponent(id)}`).then(() => undefined),

  /** Set who may control the zone; null returns it to inheriting from the parent. */
  setAccess: (id: string, access: ZoneAccess | null): Promise<void> =>
    apiClient.put(`/api/zones/${encodeURIComponent(id)}/access`, { access }).then(() => undefined),
};
