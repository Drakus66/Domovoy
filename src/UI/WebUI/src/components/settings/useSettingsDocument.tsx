// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

import { useCallback, useEffect, useRef, useState } from 'react';
import { useTranslation } from 'react-i18next';
import { apiErrorMessage, isNotFound } from '../../api/errors';
import { useCan, type Permission } from '../../store/permissions';

export interface SettingsDocument {
  /** Документ ещё грузится. */
  loading: boolean;
  /**
   * Сохранять можно: документ загружен (или его ещё нет — 404, тогда форма честно показывает
   * умолчания, и сохранение его создаст). Пока false, кнопка «Сохранить» выключена.
   */
  canSave: boolean;
  /**
   * У пользователя нет права менять этот документ (шлюз ответил бы 403): форма только для чтения,
   * «Сохранить» выключена, над формой — пояснение.
   */
  readOnly: boolean;
  /** Ошибка загрузки — показывать с кнопкой «Повторить». */
  loadError: string | null;
  retry: () => void;
  saving: boolean;
  saved: boolean;
  /** Ошибка сохранения. */
  saveError: string | null;
  /** Пользователь что-то изменил — снять отметку «Сохранено». */
  touched: () => void;
  dismissSaved: () => void;
  dismissSaveError: () => void;
  /** Сохранить; ответ сервера снова раскладывается по полям формы через `apply`. */
  save: () => Promise<void>;
}

/**
 * Загрузка и сохранение одного документа настроек (тариф, нагрузка, уведомления, интеллект…).
 *
 * Зачем. Редакторы глушили ошибку загрузки и показывали умолчания; нажатие «Сохранить» после
 * сбоя сети затирало настоящие настройки этими умолчаниями. Теперь сохранение разрешено только
 * после успешной загрузки (умолчания — только если документа нет, 404), а ошибка видна.
 *
 * `get`/`put`/`apply` можно передавать стрелками: они читаются через ref, загрузка идёт один раз
 * при монтировании и по «Повторить».
 */
export function useSettingsDocument<T>(
  get: () => Promise<T>,
  put: () => Promise<T>,
  apply: (doc: T) => void,
  options: { permission?: Permission } = {},
): SettingsDocument {
  const { t } = useTranslation('settings');
  const fns = useRef({ get, put, apply });
  fns.current = { get, put, apply };

  const [loading, setLoading] = useState(true);
  const [canSave, setCanSave] = useState(false);
  const [loadError, setLoadError] = useState<string | null>(null);
  const [saving, setSaving] = useState(false);
  const [saved, setSaved] = useState(false);
  const [saveError, setSaveError] = useState<string | null>(null);
  const [attempt, setAttempt] = useState(0);
  // Право по умолчанию — администрирование: настройки дома меняет хозяин.
  const allowed = useCan(options.permission ?? 'system.admin');

  useEffect(() => {
    let cancelled = false;
    setLoading(true);
    setLoadError(null);
    fns.current.get()
      .then((doc) => {
        if (cancelled) return;
        fns.current.apply(doc);
        setCanSave(true);
      })
      .catch((err) => {
        if (cancelled) return;
        if (isNotFound(err)) {
          setCanSave(true); // документа ещё нет: умолчания формы и есть правда, сохранение его создаст
        } else {
          setCanSave(false);
          setLoadError(apiErrorMessage(err, t('errors.loadDocument')));
        }
      })
      .finally(() => { if (!cancelled) setLoading(false); });
    return () => { cancelled = true; };
    // t не в зависимостях: смена языка не должна перечитывать документ и сбрасывать правки.
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [attempt]);

  const save = useCallback(async () => {
    if (!canSave || !allowed || saving) return;
    setSaving(true); setSaveError(null); setSaved(false);
    try {
      fns.current.apply(await fns.current.put());
      setSaved(true);
    } catch (err) {
      setSaveError(apiErrorMessage(err, t('errors.save')));
    } finally {
      setSaving(false);
    }
  }, [canSave, allowed, saving, t]);

  return {
    loading,
    canSave: canSave && allowed,
    readOnly: !allowed,
    loadError,
    retry: useCallback(() => setAttempt((n) => n + 1), []),
    saving,
    saved,
    saveError,
    touched: useCallback(() => setSaved(false), []),
    dismissSaved: useCallback(() => setSaved(false), []),
    dismissSaveError: useCallback(() => setSaveError(null), []),
    save,
  };
}
