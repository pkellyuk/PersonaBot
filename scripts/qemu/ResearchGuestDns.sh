#!/bin/sh
# Optional Ubuntu test guest setup. Pass the IPv4 resolver already in use
# on the host. Only replace QEMU's default user-network forwarders.
set -eu
dns=${1:?Supply the host LAN resolver address}
case "$dns" in *[!0-9.]*|'') exit 2 ;; esac
dev=$(ip route show default | awk 'NR==1 {print $5}')
test -n "$dev"
before=$(resolvectl dns "$dev")
case "${before#*: }" in
    '10.0.2.3'|'10.0.2.3 fec0::3') ;;
    *) echo "Keeping existing resolver: $before"; exit 0 ;;
esac
restore() {
    case "${before#*: }" in
        '10.0.2.3') resolvectl dns "$dev" 10.0.2.3 ;;
        *) resolvectl dns "$dev" 10.0.2.3 fec0::3 ;;
    esac
}
resolvectl dns "$dev" "$dns"
trap restore EXIT
timeout 4 resolvectl query --cache=no -4 www.google.com >/dev/null
trap - EXIT
resolvectl dns "$dev"
