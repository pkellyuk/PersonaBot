#!/bin/bash
# Restore/build/test without creating a distributable app. No provider account is needed.
set -euo pipefail
repo=$(cd "$(dirname "$0")/../.." && pwd)
cd "$repo"
dotnet=${PERSONABOT_DOTNET:-/tmp/personabot-dotnet10/dotnet}
if [[ ! -x "$dotnet" ]]; then
    dotnet=$(command -v dotnet || echo /opt/homebrew/bin/dotnet)
fi
export AVALONIA_TELEMETRY_OPTOUT=1 DOTNET_CLI_TELEMETRY_OPTOUT=1
"$dotnet" test PersonaBot.Mac.slnx --runtime osx-arm64 --disable-build-servers -m:1 --nologo
