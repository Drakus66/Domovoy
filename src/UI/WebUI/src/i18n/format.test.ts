// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

import { describe, it, expect } from 'vitest';
import { formatValue } from './format';

describe('formatValue', () => {
  it('пустое — «—», логическое — «вкл/выкл», число с единицей — до десятых', () => {
    expect(formatValue(null)).toBe('—');
    expect(formatValue('')).toBe('—');
    expect(formatValue(undefined, { empty: '' })).toBe('');
    expect(formatValue(true)).toBe('вкл');
    expect(formatValue(false)).toBe('выкл');
    expect(formatValue(true, { trueKey: 'devices:value.yes', falseKey: 'devices:value.no' })).toBe('Да');
    expect(formatValue(21.456, { unit: '°C' })).toBe('21.5 °C');
    expect(formatValue(3)).toBe('3');
    expect(formatValue('open')).toBe('open');
  });

  it('составное значение (цвет, массив) показывается JSON-ом, а не «[object Object]»', () => {
    expect(formatValue({ r: 255, g: 0, b: 0 })).toBe('{"r":255,"g":0,"b":0}');
    expect(formatValue([1, 2])).toBe('[1,2]');
    expect(formatValue(21.0, { unit: '°C' })).toBe('21 °C');
  });
});
