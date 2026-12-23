#!/bin/bash
# Ставит BepInEx и плагин во вторую копию Valheim — ту, что куплена на аккаунт бота и установлена через Flatpak-версию Steam.
# Запускать, когда игра там уже скачана и закрыта.
set -euo pipefail
cd "$(dirname "$0")"
MAIN="${VALHEIM_DIR:-$HOME/.local/share/Steam/steamapps/common/Valheim}"
SECOND="${SECOND_VALHEIM_DIR:-$HOME/.var/app/com.valvesoftware.Steam/.local/share/Steam/steamapps/common/Valheim}"
[ -x "$SECOND/valheim.x86_64" ] || { echo "нет игры в $SECOND: сначала установи Valheim во втором Steam (Linux-версию, без Proton)"; exit 1; }
mkdir -p "$SECOND/BepInEx"
cp -r "$MAIN/BepInEx/core" "$SECOND/BepInEx/"
cp -r "$MAIN"/{doorstop_libs,doorstop_config.ini,.doorstop_version,start_game_bepinex.sh} "$SECOND/"
# Основной Steam занимает стандартный адрес, и без этой вставки игра бота обращается к нему и падает при запуске.
sed -i '1a own=$(cat /proc/[0-9]*/environ 2>/dev/null | tr "\\0" "\\n" | grep -m1 "^Steam3Master=1"); [ -n "$own" ] \&\& export "$own"' "$SECOND/start_game_bepinex.sh"
VALHEIM_DIR="$SECOND" ./build.sh
echo 'Осталось вписать в параметры запуска Valheim во втором Steam: ./start_game_bepinex.sh %command% -console'
