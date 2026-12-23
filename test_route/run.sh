#!/bin/bash
# Проверяет plugin/Route.cs в контейнере, без запуска игры.
set -euo pipefail
cd "$(dirname "$0")/.."
GAME="${VALHEIM_DIR:-$HOME/.local/share/Steam/steamapps/common/Valheim}"
podman run --rm --security-opt label=disable -v "$PWD:/repo" -v "$GAME:/game:ro" -v valheim-bot-nuget:/root/.nuget \
  -w /repo/test_route mcr.microsoft.com/dotnet/sdk:9.0 dotnet run -v quiet
