// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

import { Typography, Link as MuiLink } from '@mui/material';
import { useTranslation } from 'react-i18next';
import { Link } from 'react-router-dom';
import { automationCountToday, homeMode, pendingProposals } from '../../store/liveData';

// One line under the dashboard title, spoken by the house spirit: current home
// rhythm + what it did today + what awaits approval. Every segment is optional —
// a failed fetch just drops its part instead of breaking the header.
export default function DomovoyDigest() {
  const { t } = useTranslation('common');
  // Режим и очередь предложений — из общего слоя: эту же пару читают ещё три компонента на экране.
  const mode = homeMode.use().data?.mode ?? null;
  const pending = pendingProposals.use().data?.length ?? null;
  // Счётчик, а не выгрузка: строке нужно одно число. Общий ресурс — опрос на паузе в скрытой вкладке.
  const actionsToday = automationCountToday.use().data ?? null;

  const parts: React.ReactNode[] = [];
  if (mode) {
    parts.push(t([`digest.greeting.${mode}`, 'digest.greeting.mode'], { mode }));
  }
  if (actionsToday !== null) {
    parts.push(actionsToday > 0
      ? t('digest.adjustmentsToday', { count: actionsToday })
      : t('digest.quietDay'));
  }
  if (pending !== null && pending > 0) {
    parts.push(
      <MuiLink key="proposals" component={Link} to="/proposals" color="inherit" underline="hover">
        {t('digest.suggestionsWaiting', { count: pending })}
      </MuiLink>,
    );
  }
  if (parts.length === 0) return null;

  return (
    <Typography variant="body2" color="text.secondary" mt={0.25}>
      {parts.map((p, i) => (
        <span key={i}>{i > 0 && ' · '}{p}</span>
      ))}
    </Typography>
  );
}
