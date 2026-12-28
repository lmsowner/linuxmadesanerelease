#!/usr/bin/env bash

# Copyright (c) 2026 LMS Developer. All rights reserved.
# Applicable licence and release scope: see LICENSE.md for details.


set -euo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
# shellcheck source=scripts/lib/deploy-common.sh
source "$SCRIPT_DIR/lib/deploy-common.sh"

lms_require_approved_licensing "$(lms_repo_root)"

lms_require_command dotnet
lms_require_command python3

REPO_ROOT="$(lms_repo_root)"
REQUIRE_PUSHED_GIT_STATE="${REQUIRE_PUSHED_GIT_STATE:-true}"
if lms_is_truthy "$REQUIRE_PUSHED_GIT_STATE"; then
  lms_require_clean_pushed_release_source "$REPO_ROOT"
fi
SOURCE_COMMIT="${LINUX_MADE_SANE_SOURCE_COMMIT:-$(lms_release_source_commit "$REPO_ROOT")}"
CONFIGURATION="${CONFIGURATION:-Release}"
RUNTIME="${RUNTIME:-linux-x64}"
SELF_CONTAINED="${SELF_CONTAINED:-false}"
APP_VERSION="$(lms_resolve_version)"
VERSION_DATE="$(lms_resolve_version_date)"
VERSION_REVISION="$(lms_resolve_version_revision)"
PACKAGE_NAME="linux-made-sane-ce-${APP_VERSION}-${RUNTIME}"
PACKAGE_ROOT="${OUTPUT_ROOT:-$REPO_ROOT/artifacts/publish/$PACKAGE_NAME}"
PACKAGE_TARBALL="${PACKAGE_TARBALL:-$REPO_ROOT/artifacts/packages/${PACKAGE_NAME}.tar.gz}"
DESKTOP_HELPER_OUTPUT_DIR="$(mktemp -d)"
DESKTOP_HELPER_ARCHIVE_DIR="$PACKAGE_ROOT/app/optional"
TOOLS_OUTPUT_DIR="$PACKAGE_ROOT/app/tools"
SDK_WORK_DIR="$(mktemp -d)"

cleanup() {
  rm -rf -- "$DESKTOP_HELPER_OUTPUT_DIR" "$SDK_WORK_DIR"
}
trap cleanup EXIT

source "$SCRIPT_DIR/lib/release-dotnet.sh"
lms_prepare_release_dotnet "$SDK_WORK_DIR"
lms_validate_version "$APP_VERSION"
lms_reset_dir "$PACKAGE_ROOT"
mkdir -p "$PACKAGE_ROOT/app" "$DESKTOP_HELPER_ARCHIVE_DIR" "$TOOLS_OUTPUT_DIR"

lms_log "Refreshing About package credits from the CE dependency graph"
for project in Web DesktopHelper; do
  dotnet restore "$REPO_ROOT/src/LinuxMadeSane.$project/LinuxMadeSane.$project.csproj" -r "$RUNTIME" /p:SelfContained="$SELF_CONTAINED"
done
python3 "$REPO_ROOT/scripts/generate-about-credits.py"
if lms_is_truthy "$REQUIRE_PUSHED_GIT_STATE" &&
   [[ -n "$(git -C "$REPO_ROOT" status --porcelain --untracked-files=normal)" ]]; then
  lms_die "release generation changed tracked source; commit and push the generated files before publishing"
fi

lms_log "Publishing CE package to $PACKAGE_ROOT/app"
dotnet publish \
  "$REPO_ROOT/src/LinuxMadeSane.Web/LinuxMadeSane.Web.csproj" \
  -c "$CONFIGURATION" \
  -r "$RUNTIME" \
  --self-contained "$SELF_CONTAINED" \
  -o "$PACKAGE_ROOT/app" \
  /p:LinuxMadeSaneVersion="$APP_VERSION" \
  /p:LinuxMadeSaneVersionDate="$VERSION_DATE" \
  /p:LinuxMadeSaneVersionRevision="$VERSION_REVISION" \
  /p:DebugType=None \
  /p:DebugSymbols=false \
  /p:PathMap="$REPO_ROOT=/_/lms" \
  /p:LinuxMadeSaneSkipPluginPackaging=true

[[ -f "$PACKAGE_ROOT/app/catalog/home-lab/apps.json" ]] ||
  lms_die "CE package is missing its configured Home Lab application catalog."
for resource in desktop_share.py install_wayland_vnc.py; do
  [[ -s "$PACKAGE_ROOT/app/Resources/DesktopSharing/$resource" ]] ||
    lms_die "CE package is missing its desktop sharing resource: $resource"
done

# Keep the authenticated application viewer outside the public static file root.
for resource in index.html viewer.js worker.js guac.js notices/Voxl-MIT.txt notices/Guacamole-LICENSE.txt notices/Guacamole-NOTICE.txt; do
  cmp -s "$REPO_ROOT/src/LinuxMadeSane.Web/Resources/ApplicationWorkspace/$resource" "$PACKAGE_ROOT/app/Resources/ApplicationWorkspace/$resource" ||
    lms_die "CE application viewer resource missing or changed: $resource"
done

if [[ -f "$PACKAGE_ROOT/app/LinuxMadeSane.DemoMode.Playwright.dll" || -f "$PACKAGE_ROOT/app/YamlDotNet.dll" ]]; then
  lms_die "Demo tooling was published into the CE host package."
fi
# The driver supports optional anonymous Chromium screenshots; browsers stay outside releases.
if find "$PACKAGE_ROOT/app" -name 'chrome-headless-shell*' -type d -print -quit | grep -q .; then
  lms_die "A browser binary cache was bundled into CE. Keep preview browsers optional."
fi

lms_log "Publishing desktop session helper to $DESKTOP_HELPER_OUTPUT_DIR"
if [[ "$RUNTIME" == linux-* ]]; then
  case "$RUNTIME" in
    linux-x64) SFTP_POLICY_CC="${SFTP_POLICY_CC:-x86_64-linux-gnu-gcc}" ;;
    linux-arm64) SFTP_POLICY_CC="${SFTP_POLICY_CC:-aarch64-linux-gnu-gcc}" ;;
    linux-arm) SFTP_POLICY_CC="${SFTP_POLICY_CC:-arm-linux-gnueabihf-gcc}" ;;
    *) lms_die "Unsupported SFTP permission helper runtime: $RUNTIME" ;;
  esac
  lms_require_command "$SFTP_POLICY_CC"
  mkdir -p "$PACKAGE_ROOT/app/sftp-policy"
  "$SFTP_POLICY_CC" -O2 -Wall -Wextra -Werror -static "$REPO_ROOT/src/native/sftp-policy/guard.c" -o "$PACKAGE_ROOT/app/sftp-policy/lms-sftp-guard"
  install -m 755 "$REPO_ROOT/src/native/sftp-policy/setup.sh" "$PACKAGE_ROOT/app/sftp-policy/setup.sh"
fi
dotnet publish \
  "$REPO_ROOT/src/LinuxMadeSane.DesktopHelper/LinuxMadeSane.DesktopHelper.csproj" \
  -c "$CONFIGURATION" \
  -r "$RUNTIME" \
  --self-contained "$SELF_CONTAINED" \
  -o "$DESKTOP_HELPER_OUTPUT_DIR" \
  /p:LinuxMadeSaneVersion="$APP_VERSION" \
  /p:LinuxMadeSaneVersionDate="$VERSION_DATE" \
  /p:LinuxMadeSaneVersionRevision="$VERSION_REVISION" \
  /p:DebugType=None \
  /p:DebugSymbols=false \
  /p:PathMap="$REPO_ROOT=/_/lms"

if lms_is_truthy "$SELF_CONTAINED"; then
  lms_verify_bundled_dotnet "$PACKAGE_ROOT/app/LinuxMadeSane.Web.runtimeconfig.json"
  lms_verify_bundled_dotnet "$DESKTOP_HELPER_OUTPUT_DIR/LinuxMadeSane.DesktopHelper.runtimeconfig.json"
fi

tar -czf "$DESKTOP_HELPER_ARCHIVE_DIR/desktop-helper.tar.gz" -C "$DESKTOP_HELPER_OUTPUT_DIR" .

install -m 0755 \
  "$REPO_ROOT/scripts/linux-made-sane-desktop-helper-setup.sh" \
  "$TOOLS_OUTPUT_DIR/linux-made-sane-desktop-helper-setup"
install -m 0755 \
  "$REPO_ROOT/scripts/linux-made-sane-desktop-helper-launcher.sh" \
  "$TOOLS_OUTPUT_DIR/linux-made-sane-desktop-helper-launcher"
install -m 0755 "$REPO_ROOT/scripts/linux-made-sane-account-link.sh" "$TOOLS_OUTPUT_DIR/linux-made-sane-account-link"
install -m 0755 "$REPO_ROOT/scripts/linux-made-sane-installation-admin.sh" "$TOOLS_OUTPUT_DIR/linux-made-sane-installation-admin"
install -m 0755 "$REPO_ROOT/scripts/linux-made-sane-caddy-setup.sh" "$TOOLS_OUTPUT_DIR/linux-made-sane-caddy-setup"
install -m 0644 "$REPO_ROOT/scripts/migrate-persistent-storage.py" "$TOOLS_OUTPUT_DIR/migrate-persistent-storage.py"
mkdir -p "$TOOLS_OUTPUT_DIR/lib"
install -m 0644 "$REPO_ROOT/scripts/lib/deploy-common.sh" "$TOOLS_OUTPUT_DIR/lib/deploy-common.sh"

printf 'ce\n' > "$PACKAGE_ROOT/edition.txt"
printf 'ce\n' > "$PACKAGE_ROOT/app/edition.txt"
printf '%s\n' "$APP_VERSION" > "$PACKAGE_ROOT/version.txt"
printf '%s\n' "$APP_VERSION" > "$PACKAGE_ROOT/app/version.txt"
printf '%s\n' "$SOURCE_COMMIT" > "$PACKAGE_ROOT/source-commit.txt"
printf '%s\n' "$SOURCE_COMMIT" > "$PACKAGE_ROOT/app/source-commit.txt"
cmp -s "$REPO_ROOT/CHANGELOG.md" "$PACKAGE_ROOT/app/CHANGELOG.md" || lms_die "Missing or stale CE release notes."
[[ "$(grep -m1 '^## ' "$PACKAGE_ROOT/app/CHANGELOG.md")" == "## $APP_VERSION" ]] || lms_die "CE change list does not match $APP_VERSION."
lms_create_tarball "$PACKAGE_ROOT" "$PACKAGE_TARBALL"
lms_cleanup_expanded_release_output "$PACKAGE_ROOT" "${OUTPUT_ROOT:+true}"

lms_log "CE package ready:"
printf 'version: %s\nartifact: %s\n' "$APP_VERSION" "$PACKAGE_TARBALL"
