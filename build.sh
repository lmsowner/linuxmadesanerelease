#!/usr/bin/env bash
set -euo pipefail
cd "$(dirname "$0")"
mkdir -p artifacts
exec 8>artifacts/ce-build.lock
flock -n 8 || { echo 'CE build already running' >&2; exit 1; }
export DOTNET_CLI_TELEMETRY_OPTOUT=1
(
 cd frontend/directory
 # Lockfile integrity is checked by npm. Reuse the local download cache.
 npm ci --prefer-offline --no-fund --no-audit
 npm test
 npm run build
)
for project in Web DesktopHelper; do
 dotnet build "src/LinuxMadeSane.$project" -c Release -p:LinuxMadeSaneSkipPluginPackaging=true
done
