// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

// Value helpers shared by the rule editors and the Automations page. Kept out of RuleEditors.tsx so that
// module exports only components (Fast Refresh / react-refresh lint rule).

/** Comparison operators offered in the UI (shared by triggers and device conditions). */
export const OPERATORS = ['eq', 'ne', 'gt', 'lt', 'gte', 'lte', 'changed'];

/** Text field ⇄ typed value: "" / "true" → true, "false" → false, numeric → number, else the raw string. */
export const parseValue = (raw: string): unknown => {
  const s = raw.trim();
  if (s === '' || s.toLowerCase() === 'true') return true;
  if (s.toLowerCase() === 'false') return false;
  const n = Number(s);
  return Number.isNaN(n) ? s : n;
};

/**
 * Typed value → text for an EDITABLE value field (booleans as on/off). Not for display: showing a value
 * to a person goes through `formatValue` in i18n/format (localized «вкл/выкл», «—» for empty).
 */
export const fmt = (v: unknown): string => {
  if (typeof v === 'boolean') return v ? 'on' : 'off';
  if (v !== null && typeof v === 'object') return JSON.stringify(v); // цвет и т.п. — объектом
  return String(v ?? '');
};
