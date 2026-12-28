#!/usr/bin/env bash

# Copyright (c) 2026 LMS Developer. All rights reserved.
# Applicable licence and release scope: see LICENSE.md for details.

# Requires Linux, OpenSSL 3.5+, nftables, and the LMS service account and cgroup.
set -euo pipefail
root=$(cd "$(dirname "$0")/../.." && pwd)
cd "$root"
exec unshare --net -- bash -eu -c '
    test "$(readlink /proc/self/ns/net)" != "$(readlink /proc/1/ns/net)"
    ip link set lo up
    directory=$(mktemp -d)
    trap "rm -rf -- \"$directory\"" EXIT
    cp src/LinuxMadeSane.Web/Resources/Security/{peer,isolation}.py scripts/tests/test-security-profiles.py "$directory"
    cd "$directory"
    python3 -B test-security-profiles.py
'
