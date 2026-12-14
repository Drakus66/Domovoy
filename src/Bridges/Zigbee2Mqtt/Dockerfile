# SPDX-License-Identifier: AGPL-3.0-or-later
# Copyright (C) 2025-2026 Ilya Dryagin
# This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.
#
# Zigbee2MQTT с запускателем Домового (стик plug-and-play, memory-bank/zigbee/plugAndPlayPlan.md).
# Образ Z2M не меняется: поверх кладётся запускатель, который сам находит координатор и стартует
# `node index.js`, когда тот есть. Версия Z2M закреплена здесь; поднимать — вместе с версией компонента.
FROM koenkk/zigbee2mqtt:2.7.1

ARG VERSION=dev
ENV LAUNCHER_VERSION=${VERSION}

COPY launcher/ /domovoy/launcher/

# API запускателя — только для шлюза внутри domovoy-network, на хост не публикуется.
EXPOSE 8099

HEALTHCHECK --interval=30s --timeout=5s --start-period=20s --retries=3 \
  CMD node -e "fetch('http://127.0.0.1:8099/health').then(r=>process.exit(r.ok?0:1),()=>process.exit(1))"

# ENTRYPOINT образа (docker-entrypoint.sh) остаётся; tini пересылает SIGTERM запускателю, тот — Z2M.
CMD ["/sbin/tini", "--", "node", "/domovoy/launcher/main.mjs"]
