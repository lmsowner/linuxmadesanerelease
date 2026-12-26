#!/bin/sh

# Copyright (c) 2026 LMS Developer. All rights reserved.
# Applicable licence and release scope: see LICENSE.md for details.

# Copyright (c) 2026 LMS Developer. All rights reserved.
set -eu
PATH=/usr/sbin:/usr/bin:/sbin:/bin
export PATH
# Match the complete curl argument list so the grant cannot be used for other URLs or files.
command='/usr/bin/curl -q -fsS --max-time 20 --max-filesize 262144 --noproxy localhost --unix-socket /run/linuxmadesane/edge-gateway/token.sock --json @- localhost/account-link'

if [ "$(id -u)" != 0 ] || [ "$#" != 2 ]; then
    echo 'Usage as root: linux-made-sane-account-link enable|disable SSH_USER' >&2
    exit 2
fi
login=$2
case "$login" in ''|[!a-z_]*|*[!a-z0-9_-]*) echo 'Invalid Linux username.' >&2; exit 2;; esac
rule="/etc/sudoers.d/linux-made-sane-account-link-$login"
case "$1" in
    enable)
        id -- "$login" >/dev/null
        test -x /usr/bin/curl
        umask 077
        tmp=$(mktemp /etc/sudoers.d/.lms-account-link.XXXXXXXX)
        trap 'rm -f -- "$tmp"' EXIT
        printf '%s ALL=(root) NOPASSWD: %s\n' "$login" "$command" > "$tmp"
        chmod 0440 "$tmp"
        visudo -cf "$tmp" >/dev/null
        mv -f -- "$tmp" "$rule"
        ;;
    disable) rm -f -- "$rule" ;;
    *) echo 'Expected enable or disable.' >&2; exit 2 ;;
esac
