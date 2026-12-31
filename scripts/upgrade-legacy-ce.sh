#!/usr/bin/env bash
# Copyright (c) 2026 LMS Developer. See LICENSE.md.
# Run only from reviewed Stable source after provisioning its verification key.
set -euo pipefail
[[ $EUID == 0 && $# == 1 && ( $1 == --prepare || $1 =~ ^[0-9]+\.[0-9]+\.[0-9]+$ ) ]] || {
    echo 'Usage: sudo scripts/upgrade-legacy-ce.sh --prepare | STABLE_VERSION' >&2
    exit 2
}
source_dir="$(cd -- "$(dirname -- "$0")" && pwd -P)"
helper=/usr/local/sbin/lms-ce-update
stage="$(mktemp /usr/local/sbin/.lms-ce-update.XXXXXXXX)"
trap 'rm -f -- "$stage"' EXIT
install -o root -g root -m 0755 "$source_dir/lms-ce-update" "$stage"
if [[ $1 == --prepare ]]; then
    # No service stop, migration, sudoers edit or replacement of another helper.
    "$stage" inspect >/dev/null
    if [[ -e $helper || -L $helper ]]; then
        [[ -f $helper && ! -L $helper ]] && cmp -s "$stage" "$helper" || {
            echo 'Existing updater differs. Review it before replacement.' >&2
            exit 1
        }
    else
        ln -T -- "$stage" "$helper"
    fi
    "$helper" inspect
    exit 0
fi
mv -Tf -- "$stage" "$helper"
if /usr/bin/systemd-run --wait --collect --unit=lms-ce-upgrade --property=Type=exec "$helper" worker stable "$1"; then
    exit 0
fi
# A killed worker cannot run its finally block. Let the root helper validate
# ownership, take the same lock and resolve its journal. Still report failure.
if [[ -f /opt/linuxmadesane/.ce-transition.json || -f /opt/linuxmadesane/ce/.updates/pending.json ]]; then
    "$helper" recover
fi
exit 1
