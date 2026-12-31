#!/usr/bin/env bash
# Copyright (c) 2026 LMS Developer. See LICENSE.md.
# Run from an authenticated CE checkout. Never execute a downloaded installer.
set -euo pipefail
root="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
exec bash "$root/scripts/install-ce.sh" "$@"
