#!/usr/bin/env bash
# Drives the PersonaBot Android probe over adb and prints the run's log when it finishes.
#   tools/probe.sh <action> [script] [timeoutSeconds]
#   tools/probe.sh push <local-file> [name]     copies a file into the app's files/scripts
#   tools/probe.sh pushfile <local-file> [name] copies a file into the app's files/
# Set ADB_SERIAL to pick a device (default: the only one attached).
set -euo pipefail
# Git Bash on Windows rewrites arguments that look like POSIX paths (/data/...) into Windows
# paths before adb sees them; device paths must pass through untouched.
export MSYS_NO_PATHCONV=1
PKG=com.personabot.probe
ADB=(adb ${ADB_SERIAL:+-s "$ADB_SERIAL"})

copy_in() {
    local source="$1" target="$2"
    local staged="/data/local/tmp/personabot-probe-$(basename "$target")"
    if command -v cygpath >/dev/null; then source="$(cygpath -w "$source")"; fi
    "${ADB[@]}" push "$source" "$staged" >/dev/null
    "${ADB[@]}" shell chmod 644 "$staged"
    "${ADB[@]}" shell run-as "$PKG" mkdir -p "files/$(dirname "$target")"
    "${ADB[@]}" shell run-as "$PKG" cp "$staged" "files/$target"
    "${ADB[@]}" shell rm -f "$staged"
    echo "copied $source -> files/$target"
}

case "${1:-}" in
    push)     copy_in "$2" "scripts/${3:-$(basename "$2")}"; exit 0 ;;
    pushfile) copy_in "$2" "${3:-$(basename "$2")}"; exit 0 ;;
    "")       echo "usage: $0 <env|exec|extract|sh|proot|push|pushfile> ..." >&2; exit 2 ;;
esac

action="$1"; script="${2:-}"; timeout="${3:-1800}"
run="$(date +%Y%m%d-%H%M%S)-$action${script:+-${script%.*}}"
"${ADB[@]}" logcat -c
extras=(--es action "$action" --es run "$run" --ei timeout "$timeout")
if [ -n "$script" ]; then
    if [ "$action" = extract ]; then extras+=(--es archive "$script"); else extras+=(--es script "$script"); fi
fi
"${ADB[@]}" shell am start -n "$PKG/.MainActivity" "${extras[@]}" >/dev/null
echo "started run $run"
deadline=$(( $(date +%s) + timeout + 60 ))
until "${ADB[@]}" logcat -d -s PersonaBotProbe:I | grep -q "PROBE_DONE run=$run"; do
    if [ "$(date +%s)" -gt "$deadline" ]; then echo "gave up waiting for $run" >&2; break; fi
    sleep 3
done
"${ADB[@]}" shell run-as "$PKG" cat "files/out/$run.log"
