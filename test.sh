#!/usr/bin/env bash
set -euo pipefail
cd "$(dirname "$0")"
source ./build.sh
python3 tests/ce-service-env.test.py
for project in tests/LinuxMadeSane.*.Tests/*.csproj; do
 dotnet test "$project" -c Release -p:LinuxMadeSaneSkipPluginPackaging=true
done
python3 scripts/tests/test-ce-auth-startup.py
for test in scripts/tests/test*update*.py; do
 if [[ -f "$test" ]]; then python3 "$test"; fi
done
