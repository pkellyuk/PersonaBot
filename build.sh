#!/usr/bin/env bash
set -euo pipefail
cd "$(dirname "$0")"

PROJECT=src/Automaton.Desktop/Automaton.Desktop.csproj

for CONFIG in Debug Release; do
    echo "=== Cleaning $CONFIG ==="
    dotnet clean "$PROJECT" -c "$CONFIG" -v quiet
    echo "=== Building $CONFIG ==="
    dotnet build "$PROJECT" -c "$CONFIG" -v quiet "$@"
done
