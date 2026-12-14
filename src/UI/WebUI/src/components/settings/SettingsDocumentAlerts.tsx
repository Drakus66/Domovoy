// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

import { useTranslation } from 'react-i18next';
import { Alert, Button } from '@mui/material';
import type { SettingsDocument } from './useSettingsDocument';

/** Общая шапка редактора: «Сохранено», ошибка сохранения и ошибка загрузки с «Повторить». */
export default function SettingsDocumentAlerts({ doc, savedText }: { doc: SettingsDocument; savedText: string }) {
  const { t } = useTranslation('settings');
  return (
    <>
      {doc.readOnly && <Alert severity="info">{t('errors.readOnly')}</Alert>}
      {doc.loadError && (
        <Alert
          severity="error"
          action={<Button color="inherit" size="small" onClick={doc.retry}>{t('errors.retry')}</Button>}
        >
          {doc.loadError}
        </Alert>
      )}
      {doc.saved && <Alert severity="success" onClose={doc.dismissSaved}>{savedText}</Alert>}
      {doc.saveError && <Alert severity="warning" onClose={doc.dismissSaveError}>{doc.saveError}</Alert>}
    </>
  );
}
