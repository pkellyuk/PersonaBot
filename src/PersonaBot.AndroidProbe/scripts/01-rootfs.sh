#!/bin/sh
# Phase 0 check 2: the Debian rootfs runs under proot and can reach Debian's mirrors.
echo "== identity"
id; uname -a; cat /etc/os-release | head -3
echo "== /proc and /dev"
ls /proc/self/ >/dev/null && echo "proc ok"; ls -la /dev/null /dev/urandom /dev/shm
echo "== DNS"
# The rootfs has no resolver config; Android does not expose one as a file. The product will
# write the active network's DNS servers here (LinkProperties); the probe uses public ones.
rm -f /etc/resolv.conf
printf 'nameserver 8.8.8.8\nnameserver 1.1.1.1\n' > /etc/resolv.conf
getent hosts deb.debian.org || echo "DNS lookup failed"
echo "== apt"
# apt drops privileges to _apt, which proot's fake root cannot really do.
echo 'APT::Sandbox::User "root";' > /etc/apt/apt.conf.d/01-personabot-proot
export DEBIAN_FRONTEND=noninteractive
start=$(date +%s)
apt-get update
echo "RESULT apt-update exit=$? seconds=$(( $(date +%s) - start ))"
