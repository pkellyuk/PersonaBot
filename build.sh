#!/usr/bin/env bash
set -euo pipefail
cd "$(dirname "$0")"

dotnet clean src/Automaton.Desktop/Automaton.Desktop.csproj -v quiet
dotnet build src/Automaton.Desktop/Automaton.Desktop.csproj -v quiet "$@"
