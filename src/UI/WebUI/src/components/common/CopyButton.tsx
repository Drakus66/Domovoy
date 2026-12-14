// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

import { useEffect, useRef, useState } from 'react';
import { useTranslation } from 'react-i18next';
import { IconButton, Tooltip } from '@mui/material';
import ContentCopyRoundedIcon from '@mui/icons-material/ContentCopyRounded';
import CheckRoundedIcon from '@mui/icons-material/CheckRounded';
import { copyText } from '../../utils/clipboard';
import { useUIStore } from '../../store/uiStore';

/**
 * Кнопка «Скопировать» с честным итогом: «Скопировано» — или «не удалось, выделите вручную», если
 * браузер не дал доступа к буферу (http в локальной сети без запасного пути).
 */
export default function CopyButton({ text, label }: { text: string; label: string }) {
  const { t } = useTranslation('common');
  const [done, setDone] = useState(false);
  const timer = useRef<number | undefined>(undefined);
  useEffect(() => () => window.clearTimeout(timer.current), []);

  const copy = async () => {
    const ok = await copyText(text);
    window.clearTimeout(timer.current);
    if (!ok) {
      // Баннер, а не подсказка: он не исчезает от движения мыши и виден на сенсорном экране.
      useUIStore.getState().showNotification('warning', t('copy.failed'));
      return;
    }
    setDone(true);
    timer.current = window.setTimeout(() => setDone(false), 1500);
  };

  return (
    <Tooltip title={done ? t('copy.done') : label}>
      <IconButton size="small" aria-label={label} onClick={() => { void copy(); }}>
        {done ? <CheckRoundedIcon fontSize="small" color="success" /> : <ContentCopyRoundedIcon fontSize="small" />}
      </IconButton>
    </Tooltip>
  );
}
