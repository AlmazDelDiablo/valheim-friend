#!/bin/bash
# Запускает Valheim с плагином. Обычный запуск из Steam остаётся без модов. Steam должен быть открыт.
# ./play.sh               — локальный мир ClaudePoC, персонаж Claude (создаются при первом запуске)
# ./play.sh Имя:Мир       — другой локальный персонаж и мир
# ./play.sh Имя:Мир:Hammer:AllPiecesUnlocked:NoWorkbench — мир для стройки: детали бесплатны и открыты, враги мирные.
#                           Пресет действует только при создании мира, ключи после него добавляются и в готовый мир
# ./play.sh menu          — только главное меню, например чтобы зайти на сервер вручную
set -euo pipefail
GAME="${VALHEIM_DIR:-$HOME/.local/share/Steam/steamapps/common/Valheim}"
START="${1:-Claude:ClaudePoC}"
[ "$START" = menu ] && START=
export VALHEIM_BOT_START="$START" SteamAppId=892970 SteamGameId=892970
cd "$GAME"
exec ./start_game_bepinex.sh valheim.x86_64 -console
