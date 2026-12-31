#!/usr/bin/env bash
# Copyright (c) 2026 LMS Developer. All rights reserved.
# Applicable licence and release scope: see LICENSE.md for details.
# Offline, opt-in profile for the standard CE systemd layout. The drop-in also
# keeps upgrades and release rollbacks from silently restoring elevated access.

lms_check_restricted_layout() {
  [[ $EUID == 0 && -z "$LMS_DEST_ROOT" ]] && lms_has_systemd ||
    lms_die "Restricted local installation needs a root console and systemd."
  [[ "$SERVICE_USER:$SERVICE_GROUP:$SERVICE_UNIT" == linuxmadesane:linuxmadesane:linux-made-sane.service &&
     "$RUNNER_USER:$RUNNER_GROUP" == linuxmadesane-runner:linuxmadesane-runner &&
     "$RUNNER_HOME:$RUNNER_WORKSPACE" == /var/lib/linuxmadesane/runner:/var/lib/linuxmadesane/runner/workspace &&
     "$INSTALL_ROOT:$CONFIG_ROOT:$DATA_ROOT" == /opt/linuxmadesane/ce:/etc/linuxmadesane/ce:/var/lib/linuxmadesane/ce &&
     "$UPDATE_HELPER_PATH" == /usr/local/sbin/lms-ce-update ]] ||
    lms_die "Restricted local installation requires the standard paths and dedicated accounts."
  [[ -f "$APP_SOURCE/tools/linux-made-sane-installation-admin" && ! -L "$APP_SOURCE/tools/linux-made-sane-installation-admin" ]] ||
    lms_die "Restricted mode requires the installation administrator console recovery tool."
  ! lms_is_truthy "$INSTALL_DESKTOP_HELPER" || lms_die "Restricted mode excludes Desktop Assistant."
  local account home group path
  for path in /opt/linuxmadesane /etc/linuxmadesane /var/lib/linuxmadesane "$SERVICE_POLICY_DIR"; do
    [[ -e $path ]] || continue
    [[ $(stat -c %u "$path") == 0 && -z $(find "$path" -maxdepth 0 -perm /022 -print) ]] ||
      lms_die "Restricted profile requires a root-controlled parent directory: $path"
  done
  if [[ -e "$CURRENT_DIR" || -L "$CURRENT_DIR" ]]; then
    [[ -L "$CURRENT_DIR" && -d "$CURRENT_DIR" &&
       $(dirname "$(realpath "$CURRENT_DIR")") == "$INSTALL_ROOT/releases" ]] ||
      lms_die "Review the existing release link before restricted installation."
  fi
  if [[ -d "$SERVICE_POLICY_DIR" ]] &&
      [[ -n $(find "$SERVICE_POLICY_DIR" -maxdepth 1 -name '*.conf' ! -name '50-restricted-local.conf' -print) ]]; then
    lms_die "Review existing service drop-ins before applying the restricted profile."
  fi
  for account in "$SERVICE_USER" "$RUNNER_USER"; do
    id -u "$account" >/dev/null 2>&1 || continue
    home=$INSTALL_ROOT
    if [[ $account == "$RUNNER_USER" ]]; then home=$RUNNER_HOME; fi
    [[ $(id -u "$account") != 0 && $(id -gn "$account") == "$account" &&
       $(getent passwd "$account" | cut -d: -f6) == "$home" ]] ||
      lms_die "Unexpected account layout for $account. Review manually."
    if [[ $account == "$SERVICE_USER" && $(getent passwd "$account" | cut -d: -f7) != /usr/sbin/nologin ]]; then
      lms_die "The service account must be a dedicated non-login user."
    fi
    for group in $(id -Gn "$account"); do
      [[ $group == "$account" || $group == "$RUNNER_GROUP" ]] ||
        lms_die "Review additional group $group for $account before continuing."
    done
    if pgrep -u "$account" >/dev/null; then
      lms_die "Stop the service and close all runner sessions before restricted installation."
    else
      [[ $? == 1 ]] || lms_die "Unable to check running processes for $account."
    fi
  done
  if getent group "$SERVICE_GROUP" >/dev/null; then
    [[ -z $(getent group "$SERVICE_GROUP" | cut -d: -f4) &&
       -z $(getent passwd | awk -F: -v gid="$(getent group "$SERVICE_GROUP" | cut -d: -f3)" '$4 == gid && $1 != "linuxmadesane"') ]] ||
      lms_die "Restricted installation requires a private service group."
  fi
  for path in "$INSTALL_ROOT" "$INSTALL_ROOT/releases" "$CONFIG_ROOT" "$DATA_ROOT" "$CONFIG_ROOT/ssh" \
      "$RUNNER_HOME" "$RUNNER_WORKSPACE" "$RUNNER_HOME/.ssh" "$SERVICE_POLICY_DIR"; do
    [[ ! -L $path && $(realpath -m "$path") == "$path" && ( ! -e $path || -d $path ) ]] ||
      lms_die "Unexpected restricted directory: $path"
  done
  [[ ! -e "$RELEASE_DIR" && ! -L "$RELEASE_DIR" ]] || lms_die "Release path already in use."
  for path in "$ENV_FILE" "$ENV_FILE.lms-update-backup" "$UNIT_FILE" "$SERVICE_POLICY"; do
    [[ ! -L $path && ( ! -e $path || ( -f $path && $(stat -c %h "$path") == 1 ) ) ]] ||
      lms_die "Unexpected restricted file: $path"
  done
  [[ ! -e "$SERVICE_POLICY" ]] || cmp -s "$SERVICE_POLICY" "$REPO_ROOT/deploy/systemd/restricted-local.conf" ||
    lms_die "Review local changes to the restricted service policy."
  visudo -c >/dev/null || lms_die "Check the sudo configuration before migration."
  # Exact ownership and byte comparisons protect locally maintained grants.
  for path in /etc/sudoers.d/linux-made-sane{,-update,-desktop-helper}; do
    [[ -e $path || -L $path ]] || continue
    [[ -f $path && ! -L $path && $(stat -c '%u:%g:%a:%h' "$path") == 0:0:440:1 ]] &&
      lms_previous_grant "${path##*/}" | cmp -s - "$path" ||
      lms_die "Unrecognised sudo policy $path. Review manually before migration."
  done
}

# Evaluate the actual policy with only the recognised LMS rules hidden. The
# mount namespace vanishes on exit. No host rule is edited for this check.
lms_preview_sudo_retirement() {
  local blank="$STAGING_DIR/no-grants"
  install -m 0440 -o root -g root /dev/null "$blank"
  unshare --mount --propagation private -- bash -eu -c "$(declare -f lms_verify_no_sudo)"'
    for file in /etc/sudoers.d/linux-made-sane{,-update,-desktop-helper}; do
      [[ -e $file ]] || continue
      mount --bind "$1" "$file"
    done
    visudo -c >/dev/null
    lms_verify_no_sudo "$2" "$3"
  ' preview "$blank" "$SERVICE_USER" "$RUNNER_USER"
}

lms_verify_no_sudo() {
  local account report
  for account in "$@"; do
    id -u "$account" >/dev/null 2>&1 || continue
    # Some sudo versions return success for a listing with no permitted commands.
    report=$(LC_ALL=C sudo -n -l -U "$account" 2>&1) || true
    if [[ $report != "User $account is not allowed to run sudo on "* || $report == *$'\n'* ]]; then
      echo "Could not verify absence of sudo grants for $account. Keep the service stopped and review sudo -l." >&2
      return 1
    fi
  done
}

lms_previous_grant() {
  case "$1" in
    linux-made-sane)
      printf '%s ALL=(ALL) NOPASSWD:ALL\n' linuxmadesane linuxmadesane-runner ;;
    linux-made-sane-update)
      if grep -q 'lms-ce-update' /etc/sudoers.d/linux-made-sane-update; then
        echo 'linuxmadesane ALL=(root) NOPASSWD: /usr/local/sbin/lms-ce-update stable *, /usr/local/sbin/lms-ce-update preview *'
      else
        printf 'linuxmadesane ALL=(root) NOPASSWD: /usr/local/sbin/linux-made-sane-update%s\n' '' ' *'
      fi ;;
    linux-made-sane-desktop-helper)
      printf 'linuxmadesane ALL=(root) NOPASSWD: /usr/local/sbin/linux-made-sane-desktop-helper-setup %s\n' \
        status enable disable desktop-status desktop-disable desktop-enable ;;
    *) return 1 ;;
  esac
}

lms_apply_restricted_policy() {
  local path
  install -d -o root -g root -m 0755 "$SERVICE_POLICY_DIR"
  if [[ ! -e "$SERVICE_POLICY" ]]; then
    install -o root -g root -m 0644 "$REPO_ROOT/deploy/systemd/restricted-local.conf" "$SERVICE_POLICY"
  fi
  systemctl daemon-reload
  # Never put grants back automatically, even when a later release step fails.
  for path in /etc/sudoers.d/linux-made-sane{,-update,-desktop-helper}; do
    [[ -e "$path" ]] || continue
    lms_previous_grant "${path##*/}" | cmp -s - "$path" || lms_die "Policy changed during restricted installation."
    rm -- "$path"
    lms_log "Retired managed policy $path"
  done
  visudo -c >/dev/null
  if id -u "$RUNNER_USER" >/dev/null 2>&1; then
    usermod --lock --expiredate 1 --shell /usr/sbin/nologin "$RUNNER_USER"
    if id -Gn "$SERVICE_USER" | tr ' ' '\n' | grep -Fxq "$RUNNER_GROUP"; then
      gpasswd -d "$SERVICE_USER" "$RUNNER_GROUP"
    fi
  fi
  for path in "$RUNNER_HOME" "$RUNNER_HOME/.ssh" "$RUNNER_WORKSPACE" "$CONFIG_ROOT/ssh"; do
    [[ -d $path ]] || continue
    chown root:root "$path"
    chmod 0700 "$path"
  done
  lms_verify_no_sudo "$SERVICE_USER" "$RUNNER_USER"
  chown root:root "$INSTALL_ROOT" "$INSTALL_ROOT/releases" "$CONFIG_ROOT"
  chmod 0755 "$INSTALL_ROOT" "$INSTALL_ROOT/releases" "$CONFIG_ROOT"
  if [[ -e "$ENV_FILE" ]]; then
    chown root:"$SERVICE_GROUP" "$ENV_FILE"
    chmod 0640 "$ENV_FILE"
  fi
  lms_log "Restricted mode: use the root console for administration, upgrades and recovery. Local SSH, sudo, in-app upgrades and Desktop Assistant are disabled."
}
