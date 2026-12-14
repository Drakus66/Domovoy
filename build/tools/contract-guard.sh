#!/usr/bin/env bash
# SPDX-License-Identifier: AGPL-3.0-or-later
# Copyright (C) 2025-2026 Ilya Dryagin
# This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.
#
# Страж контракта (Эпик 3K).
#
# Domovoy обновляется покомпонентно, и решатель зависимостей доверяет ровно тому, что
# объявлено в build/components.json. Изменение контракта без объявления — единственный
# способ тихо получить несовместимое обновление на боевом доме, и заметить это глазами
# в диффе владелец не обязан.
#
# Правило — по каждому коммиту диапазона, который трогает контрактные пути: либо он сам или
# более поздний коммит диапазона меняет build/components.json по существу, либо тело ЭТОГО
# коммита несёт строку `Compat: none`. Одна такая строка в одном коммите не прикрывает чужие
# контрактные правки рядом. Правка одних комментариев (`_comment`, `_busComment`…) в
# components.json поднятием версии не считается — см. components-changed.mjs.
# Оба варианта видны в истории, поэтому аудит дешёвый:
#     git log --grep='^Compat: none'
#
# Использование:
#     build/tools/contract-guard.sh <base-ref> <head-ref>
#     build/tools/contract-guard.sh HEAD~1 HEAD        # локально, перед коммитом

set -euo pipefail

BASE="${1:-}"
HEAD_REF="${2:-HEAD}"

if [ -z "$BASE" ] || ! git rev-parse --verify --quiet "$BASE" >/dev/null; then
  echo "contract-guard: базовая ревизия '$BASE' недоступна — проверка пропущена."
  echo "Так бывает на первом пуше ветки: сравнивать не с чем."
  exit 0
fi

# Пути, изменение которых способно поменять совместимость.
#
# src/Plugins/*/plugin.json — объявленная поверхность плагина (id, capability, подписки, схема
# настроек, ресурсные требования). Плагины едут внутри образа plugin-supervisor, поэтому их
# манифест — такой же контракт с супервизором и UI, как Endpoints/ у сервиса.
# src/Services/Domovoy.PluginSupervisor/Program.cs — HTTP-API супервизора (plugin-api: /api/plugins,
# интроспекция токенов плагинов) описан прямо там, минимальными эндпоинтами, а не в Endpoints/.
CONTRACT_PATTERNS='^(src/Common/Domovoy\.Contracts/|src/Services/Domovoy\.PluginSupervisor/Program\.cs$|src/Gateway/[^/]+/Endpoints/|src/Gateway/[^/]+/Controllers/|src/Services/[^/]+/Endpoints/|src/Services/[^/]+/Controllers/|src/Plugins/[^/]+/plugin\.json$|docker-compose\.yml$)'

HERE="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
TMP="$(mktemp -d)"
trap 'rm -rf "$TMP"' EXIT

# Изменил ли коммит build/components.json по существу (не только комментарии).
components_bumped() {
  local commit="$1"
  git diff-tree --no-commit-id --name-only -r --root "$commit" | grep -qx 'build/components\.json' || return 1
  git show "$commit^:build/components.json" > "$TMP/old.json" 2>/dev/null || : > "$TMP/old.json"
  git show "$commit:build/components.json" > "$TMP/new.json" 2>/dev/null || : > "$TMP/new.json"
  node "$HERE/components-changed.mjs" "$TMP/old.json" "$TMP/new.json"
}

FAILED=""
TOUCHED_ANY=""
BUMPED_LATER=""

# От новых к старым: объявление в components.json прикрывает свой коммит и все более ранние —
# так и пишут: сначала правка контракта, потом (или в том же коммите) поднятие версий.
# Слияния пропускаются: их содержимое — коммиты, проверенные по одному.
for COMMIT in $(git rev-list --no-merges "$BASE..$HEAD_REF"); do
  if components_bumped "$COMMIT"; then
    BUMPED_LATER="$COMMIT"
  fi

  TOUCHED="$(git diff-tree --no-commit-id --name-only -r --root "$COMMIT" | grep -E "$CONTRACT_PATTERNS" || true)"
  [ -z "$TOUCHED" ] && continue
  TOUCHED_ANY=1

  if [ -n "$BUMPED_LATER" ]; then
    echo "contract-guard: $(git log -1 --format='%h %s' "$COMMIT") — объявлено в build/components.json ($(git rev-parse --short "$BUMPED_LATER"))."
    continue
  fi

  # Осознанный обход: автор утверждает, что изменение обратно совместимо.
  if git log -1 --format=%B "$COMMIT" | grep -qE '^Compat: none[[:space:]]*$'; then
    echo "contract-guard: $(git log -1 --format='%h %s' "$COMMIT") — 'Compat: none', принято."
    continue
  fi

  FAILED="$FAILED
  $(git log -1 --format='%h %s' "$COMMIT"):
$(printf '%s\n' "$TOUCHED" | sed 's/^/      /')"
done

if [ -z "$TOUCHED_ANY" ]; then
  echo "contract-guard: контрактные пути не затронуты."
  exit 0
fi

if [ -z "$FAILED" ]; then
  echo "contract-guard: порядок. Все обходы: git log --grep='^Compat: none'"
  exit 0
fi

cat >&2 <<EOF

contract-guard: коммиты затрагивают контракт, но ни объявления в build/components.json
(по существу, не только комментарии) в них или после них, ни строки 'Compat: none' в их теле нет.

Коммиты и затронутые пути:$FAILED

Нужно одно из двух:

  1. Объявить изменение в build/components.json:
       • шина (Domovoy.Contracts): ломающее изменение payload/типа → новый .vN в MessageTypes
         И поднять bus.speaks/bus.understands затронутых компонентов; обратно совместимое
         добавление → только speaks;
       • HTTP между сервисами: добавили эндпоинт или поле → provides.<интерфейс>.version +1;
         убрали или изменили семантику → ещё и minCompat = новой версии; начали пользоваться
         новым эндпоинтом → requires.<интерфейс> у потребителя;
       • топология: новый сервис/env/том/порт → поднять build/topology/manifest.json version
         и добавить requires.topology тем, кому новое поле нужно.

  2. Если изменение обратно совместимо и версий поднимать не надо — подтвердить это явно,
     добавив в тело КАЖДОГО такого коммита отдельную строку:

       Compat: none

Правила целиком: docs/architecture/coding_standards_ru.md, раздел «Контракты и совместимость».

EOF
exit 1
