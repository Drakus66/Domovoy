// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

/**
 * Скопировать текст в буфер обмена. Возвращает, получилось ли.
 *
 * Зачем запасной путь. `navigator.clipboard` есть только в «безопасном контексте» (https или
 * localhost), а Домовой в доме обычно открывают по http на адресе в локальной сети — там его нет, и
 * кнопка «Скопировать» молча ничего не делала (а это одноразовый секрет токена). Тогда копируем
 * старым способом — через скрытое поле и `execCommand('copy')`; не вышло и так — вызывающий говорит
 * человеку честно и предлагает выделить текст вручную.
 */
export async function copyText(text: string): Promise<boolean> {
  try {
    if (typeof navigator !== 'undefined' && navigator.clipboard && window.isSecureContext) {
      await navigator.clipboard.writeText(text);
      return true;
    }
  } catch {
    // запрещено политикой или нет фокуса — пробуем запасной путь
  }
  return legacyCopy(text);
}

function legacyCopy(text: string): boolean {
  if (typeof document === 'undefined') return false;
  const area = document.createElement('textarea');
  area.value = text;
  area.setAttribute('readonly', '');
  area.style.position = 'fixed';
  area.style.top = '-1000px';
  area.style.opacity = '0';
  document.body.appendChild(area);
  const previous = document.activeElement as HTMLElement | null;
  try {
    area.select();
    area.setSelectionRange(0, text.length);
    return typeof document.execCommand === 'function' && document.execCommand('copy');
  } catch {
    return false;
  } finally {
    document.body.removeChild(area);
    previous?.focus?.();
  }
}
