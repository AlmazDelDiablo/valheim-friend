#!/bin/bash
# Собирает плагин в контейнере и кладёт его в папку игры.
set -euo pipefail
cd "$(dirname "$0")"
GAME="${VALHEIM_DIR:-$HOME/.local/share/Steam/steamapps/common/Valheim}"
podman run --rm --security-opt label=disable -v "$PWD/plugin:/src" -v "$GAME:/game:ro" -v valheim-bot-nuget:/root/.nuget \
  -w /src mcr.microsoft.com/dotnet/sdk:9.0 dotnet build -c Release -v quiet --nologo
mkdir -p "$GAME/BepInEx/plugins"
# удаляем старый файл, а не пишем поверх: он может быть открыт запущенной игрой
cp --remove-destination plugin/bin/Release/net48/ValheimBot.dll "$GAME/BepInEx/plugins/"
echo "installed into $GAME/BepInEx/plugins"
