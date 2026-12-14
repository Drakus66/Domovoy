// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

import { ReactNode, useEffect, useRef, useState } from 'react';
import { useTranslation } from 'react-i18next';
import {
  Container, Box, Typography, Stack, TextField, Card, CardContent, CardActionArea, Collapse,
} from '@mui/material';
import PlaceRoundedIcon from '@mui/icons-material/PlaceRounded';
import CalendarMonthRoundedIcon from '@mui/icons-material/CalendarMonthRounded';
import PaletteRoundedIcon from '@mui/icons-material/PaletteRounded';
import ExpandMoreRoundedIcon from '@mui/icons-material/ExpandMoreRounded';
import PersonRoundedIcon from '@mui/icons-material/PersonRounded';
import BackupRoundedIcon from '@mui/icons-material/BackupRounded';
import TabletMacRoundedIcon from '@mui/icons-material/TabletMacRounded';
import BoltRoundedIcon from '@mui/icons-material/BoltRounded';
import SpeedRoundedIcon from '@mui/icons-material/SpeedRounded';
import AccountTreeRoundedIcon from '@mui/icons-material/AccountTreeRounded';
import PsychologyRoundedIcon from '@mui/icons-material/PsychologyRounded';
import NotificationsActiveRoundedIcon from '@mui/icons-material/NotificationsActiveRounded';
import SystemUpdateAltRoundedIcon from '@mui/icons-material/SystemUpdateAltRounded';
import ForumRoundedIcon from '@mui/icons-material/ForumRounded';
import DeveloperBoardRoundedIcon from '@mui/icons-material/DeveloperBoardRounded';
import { securityApi, User } from '../api/security';
import { getCurrentUserId, setCurrentUserId } from '../api/currentUser';
import KioskSettings from '../components/kiosk/KioskSettings';
import LocationEditor from '../components/settings/LocationEditor';
import CalendarEditor from '../components/settings/CalendarEditor';
import BackupsEditor from '../components/settings/BackupsEditor';
import TariffEditor from '../components/settings/TariffEditor';
import LoadManagementEditor from '../components/settings/LoadManagementEditor';
import IntelligenceEditor from '../components/settings/IntelligenceEditor';
import NotificationSettingsEditor from '../components/settings/NotificationSettingsEditor';
import PowerTopologyEditor from '../components/settings/PowerTopologyEditor';
import UpdatesEditor from '../components/settings/UpdatesEditor';
import AssistantTokensEditor from '../components/settings/AssistantTokensEditor';
import EsphomeBuilderCard from '../components/settings/EsphomeBuilderCard';
import ZigbeeAdapterCard from '../components/zigbee/ZigbeeAdapterCard';
import UsbRoundedIcon from '@mui/icons-material/UsbRounded';
import FirmwareInventoryTable from '../components/settings/FirmwareInventoryTable';
import EspHomeApiBoardsCard from '../components/settings/EspHomeApiBoardsCard';
import ColorModeToggle from '../components/theme/ColorModeToggle';
import ThemePicker from '../components/theme/ThemePicker';
import LanguagePicker from '../components/i18n/LanguagePicker';

// A collapsible settings card. Collapsed by default so a long section (e.g. the location
// map) doesn't dominate the page — the header stays a compact, clickable summary row.
// Children stay mounted (no unmountOnExit) so form state survives a collapse.
function Section({
  icon, title, caption, defaultOpen = false, id, lazy = false, children,
}: {
  icon: ReactNode; title: string; caption?: string; defaultOpen?: boolean; id?: string;
  /** Не монтировать содержимое, пока секцию не раскрыли. Для секций, которые при монтировании
   *  делают дорогие запросы: Collapse только прячет детей, но продолжает их рендерить. */
  lazy?: boolean;
  children: ReactNode;
}) {
  // Секция с id адресуема якорем: уведомление «доступно обновление» ведёт на /settings#updates,
  // и по такой ссылке нужная секция должна открыться сама, а не встретить свёрнутым заголовком.
  const anchored = id !== undefined && typeof window !== 'undefined' && window.location.hash === `#${id}`;
  const [open, setOpen] = useState(defaultOpen || anchored);
  const ref = useRef<HTMLDivElement | null>(null);
  // Раз открыв, содержимое больше не размонтируем — иначе сворачивание теряло бы введённое.
  const [everOpened, setEverOpened] = useState(defaultOpen || anchored);

  useEffect(() => {
    if (open) setEverOpened(true);
  }, [open]);

  useEffect(() => {
    if (anchored) ref.current?.scrollIntoView({ behavior: 'smooth', block: 'start' });
  }, [anchored]);

  return (
    <Card variant="outlined" sx={{ mb: 3 }} id={id} ref={ref}>
      <CardActionArea onClick={() => setOpen((o) => !o)} aria-expanded={open}>
        <Box sx={{ px: 2, py: 1.5, display: 'flex', alignItems: 'center', gap: 1.5 }}>
          {icon}
          <Typography fontWeight={700} sx={{ flex: 1 }}>{title}</Typography>
          <ExpandMoreRoundedIcon
            sx={{ color: 'text.secondary', transition: 'transform 0.2s', transform: open ? 'rotate(180deg)' : 'none' }}
          />
        </Box>
      </CardActionArea>
      <Collapse in={open} timeout="auto">
        <CardContent sx={{ pt: 0 }}>
          {caption && (
            <Typography variant="caption" color="text.secondary" display="block" mb={2}>{caption}</Typography>
          )}
          {lazy && !everOpened ? null : children}
        </CardContent>
      </Collapse>
    </Card>
  );
}

export default function Settings() {
  const { t } = useTranslation('settings');
  const { t: tk } = useTranslation('kiosk');

  // Self-declared user for attribution (Epic 2G tail — NOT auth, Phase 3 replaces this).
  const [users, setUsers] = useState<User[]>([]);
  const [currentUser, setCurrentUser] = useState<string>(getCurrentUserId() ?? '');

  // Local users (Epic 2E model) for the self-declaration picker.
  useEffect(() => {
    securityApi.getUsers().then(setUsers).catch(() => setUsers([]));
  }, []);

  const pickUser = (id: string) => {
    setCurrentUser(id);
    setCurrentUserId(id || null);
  };

  // Секции местоположения, календаря и бэкапов — самостоятельные компоненты со своим состоянием:
  // ввод в поле перерисовывает только свою секцию, а не всю страницу вместе с картой.
  return (
    <Container maxWidth="lg">
      <Box py={{ xs: 3, md: 4 }}>
        <Box mb={2}>
          <Typography variant="h4" component="h1" fontWeight={700}>{t('title')}</Typography>
          <Typography variant="caption" color="text.secondary">{t('caption')}</Typography>
        </Box>

        {/* ── Location ─────────────────────────────────────────────── */}
        <Section icon={<PlaceRoundedIcon color="primary" />} title={t('location.title')} caption={t('location.caption')}>
          <LocationEditor />
        </Section>

        {/* ── Calendar ─────────────────────────────────────────────── */}
        <Section icon={<CalendarMonthRoundedIcon color="primary" />} title={t('calendar.title')} caption={t('calendar.caption')}>
          <CalendarEditor />
        </Section>

        {/* ── Backups (Epic 3A) ────────────────────────────────────── */}
        <Section icon={<BackupRoundedIcon color="primary" />} title={t('backups.title')} caption={t('backups.caption')}>
          <BackupsEditor />
        </Section>

        {/* ── Updates (Epic 3K) ────────────────────────────────────── */}
        <Section
          id="updates"
          lazy
          icon={<SystemUpdateAltRoundedIcon color="primary" />}
          title={t('updates.title')}
          caption={t('updates.caption')}
        >
          <UpdatesEditor />
        </Section>

        {/* ── Assistant: house tools over MCP and their tokens (assistant phase 1) ── */}
        <Section
          id="assistant"
          lazy
          icon={<ForumRoundedIcon color="primary" />}
          title={t('assistant.title')}
          caption={t('assistant.caption')}
        >
          <AssistantTokensEditor />
        </Section>

        {/* ── Device firmware: inventory of boards (Epic 4O phase 1) + the ESPHome builder (ESP32 step 0;
             compose profile `esphome`) ── */}
        <Section
          id="esphome"
          lazy
          icon={<DeveloperBoardRoundedIcon color="primary" />}
          title={t('esphome.title')}
          caption={t('esphome.caption')}
        >
          <FirmwareInventoryTable />
          <Typography variant="subtitle2" mt={3}>{t('apiBoards.title')}</Typography>
          <Typography variant="body2" color="text.secondary" mb={1}>{t('apiBoards.caption')}</Typography>
          <EspHomeApiBoardsCard />
          <Typography variant="subtitle2" mt={3} mb={1}>{t('esphome.builderTitle')}</Typography>
          <EsphomeBuilderCard />
        </Section>

        {/* ── Zigbee coordinator: the way in when no stick has ever been plugged in — a network coordinator is
             set here too (stick plug-and-play, topology 13) ── */}
        <Section
          id="zigbee"
          lazy
          icon={<UsbRoundedIcon color="primary" />}
          title={t('zigbee.title')}
          caption={t('zigbee.caption')}
        >
          <ZigbeeAdapterCard />
        </Section>

        {/* ── Tariff (Epic 3C) ─────────────────────────────────────── */}
        <Section icon={<BoltRoundedIcon color="primary" />} title={t('tariff.title')} caption={t('tariff.caption')}>
          <TariffEditor />
        </Section>

        {/* ── Electrical topology (Epic 3C-D) ─────────────────────── */}
        <Section
          icon={<AccountTreeRoundedIcon color="primary" />}
          title={t('powerTopology.title')}
          caption={t('powerTopology.caption')}
        >
          <PowerTopologyEditor />
        </Section>

        {/* ── Load management (Epic 3C-LM) ────────────────────────── */}
        <Section icon={<SpeedRoundedIcon color="primary" />} title={t('loadManagement.title')} caption={t('loadManagement.caption')}>
          <LoadManagementEditor />
        </Section>

        {/* ── Intelligence layer (Epic 3I) ────────────────────────── */}
        <Section icon={<PsychologyRoundedIcon color="primary" />} title={t('intelligence.title')} caption={t('intelligence.caption')}>
          <IntelligenceEditor />
        </Section>

        {/* ── Notification discipline (Epic 3F) ────────────────────── */}
        <Section icon={<NotificationsActiveRoundedIcon color="primary" />} title={t('notifications.title')} caption={t('notifications.caption')}>
          <NotificationSettingsEditor />
        </Section>

        {/* ── Who am I (self-declared attribution, not auth) ────────── */}
        <Section icon={<PersonRoundedIcon color="primary" />} title={t('whoami.title')} caption={t('whoami.caption')}>
          <TextField
            select size="small" sx={{ minWidth: 260 }}
            label={t('whoami.label')}
            value={currentUser}
            onChange={(e) => pickUser(e.target.value)}
            SelectProps={{ native: true }}
            InputLabelProps={{ shrink: true }}
          >
            <option value="">{t('whoami.anonymous')}</option>
            {users.map((u) => (
              <option key={u.id} value={u.id}>{u.displayName}</option>
            ))}
          </TextField>
        </Section>

        {/* ── Appearance ───────────────────────────────────────────── */}
        <Section icon={<PaletteRoundedIcon color="primary" />} title={t('appearance.title')} caption={t('appearance.caption')}>
            <Stack direction="row" spacing={1} alignItems="center">
              <LanguagePicker />
              <ThemePicker />
              <ColorModeToggle />
            </Stack>
        </Section>

        <Section icon={<TabletMacRoundedIcon color="primary" />} title={tk('title')} caption={tk('caption')}>
          <KioskSettings />
        </Section>
      </Box>
    </Container>
  );
}
