// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

import { Stack, Typography } from '@mui/material';

/** Label/value line for the technical block — long ids wrap instead of widening the panel. */
export default function TechRow({ label, value, mono }: { label: string; value: string; mono?: boolean }) {
  return (
    <Stack direction="row" spacing={1} alignItems="baseline">
      <Typography variant="caption" color="text.secondary" sx={{ minWidth: 104, flexShrink: 0 }}>{label}</Typography>
      <Typography
        variant="caption"
        sx={{ wordBreak: 'break-all', fontFamily: mono ? 'monospace' : undefined }}
      >
        {value}
      </Typography>
    </Stack>
  );
}
