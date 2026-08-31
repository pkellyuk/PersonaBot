#!/usr/bin/env bash
# Sets the Basic-auth password for the Automaton WebUI.
#
# OpenSSL 3.5's interactive "openssl passwd -6" reports "Verify failure" even
# when both entries match, so the confirmation is done here in bash and the
# hash is produced with -stdin, which has no verify step.
#
# The password is never passed as an argument (it would show in ps) and never
# echoed (so it stays out of scrollback and history).
#
# Run with: sudo bash set-webui-password.sh [username]
set -euo pipefail

USER_NAME="${1:-operator}"
FILE=/etc/nginx/.htpasswd-automaton

[ "$(id -u)" -eq 0 ] || { echo "run me with sudo"; exit 1; }

read -rsp "Password for '$USER_NAME': " PW1; echo
read -rsp "Repeat: "                    PW2; echo

[ -n "$PW1" ]        || { echo "empty password, nothing written"; exit 1; }
[ "$PW1" = "$PW2" ]  || { echo "passwords differ, nothing written"; exit 1; }

HASH="$(printf '%s' "$PW1" | openssl passwd -6 -stdin)"
unset PW1 PW2

printf '%s:%s\n' "$USER_NAME" "$HASH" > "$FILE"
chmod 640 "$FILE"
chown root:www-data "$FILE"

echo "wrote $FILE for user '$USER_NAME'"
ls -l "$FILE"
