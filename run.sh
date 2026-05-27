#!/usr/bin/env bash
set -euo pipefail
cd "$(dirname "$0")"

dotnet run --project src/Automaton.Desktop/Automaton.Desktop.csproj "$@"
