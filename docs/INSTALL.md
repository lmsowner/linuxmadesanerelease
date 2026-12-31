# Install and upgrade CE

## Before starting

Use a supported Linux host with systemd, Bash, Python 3, OpenSSL and HTTPS certificate roots. Signed packages target x86-64 and ARM64. Use a trusted, reviewed checkout of the exact [published Stable tag](https://github.com/lmsowner/linuxmadesanerelease/releases/latest) for installer code. Match the tag to VERSION. Keep a separate console session available and take a recoverable backup before changing a server.

Obtain each channel's **public** RSA key from your release administrator and independently compare its fingerprint with the one approved for that channel. If you cannot establish trust, stop. Never trust a key just because it came with a package. Use the helper from the verified Stable source tree. Supply the approved SHA-256 fingerprint of the DER public key as 64 lowercase hexadecimal characters. Obtain it separately from the file.

```bash
sudo ./scripts/lms-ce-update add-key stable "$STABLE_PUBLIC_KEY_SHA256" /secure/stable.pem
```

For approved Preview installations, repeat with `preview` and its own public key and fingerprint. The helper refuses shared keys. Adding a key leaves the existing keys and channel selection intact. Rotate by adding the approved replacement first, then withdraw obsolete keys after verification. Remove revoked keys immediately. Never place private keys on clients.

## Fresh installation

Run from the trusted release directory. Stable is the default.

```bash
sudo ./install.sh --signed-version "$(cat VERSION)"
sudo systemctl status linux-made-sane.service
curl -fsS http://127.0.0.1:5080/healthz
```

Use the installer output to complete initial setup. The default location is /opt/linuxmadesane/ce, with settings in /etc/linuxmadesane/ce and data and protection keys under /var/lib/linuxmadesane/ce. The local health URL uses the configured HTTP port, normally 5080. Review [host security](SECURITY.md) first. Options include `--service-port 5095`, `--no-local-ssh`, `--no-local-sudo`, `--skip-system-packages` and `--no-desktop-helper`.

## Early access

Prefer an isolated system. Preview is experimental. Features may disappear, data formats may change and the corresponding source may not be public yet. Avoid production use. Review the approved terms for the specific Preview. If terms, keys or a signed Preview are unavailable, stay on Stable.

In **Updates**, choose Preview, confirm and save. Check for updates and review the offered version before installing. For a new test server only, after [verifying the Preview](RELEASES.md) and reading its terms:

```bash
read -r -p 'Approved Preview version without v: ' version
sudo ./install.sh --channel preview --confirm-preview --signed-version "$version"
```

Return to Stable in Updates to stop Preview offers. This does not install an older version. Wait for a newer compatible Stable.

## Upgrade an existing installation

Use Updates as an administrator. For console maintenance use the exact newer compatible release advertised in the [verified manifest](RELEASES.md). The helper starts a separate systemd job. Confirm the result before treating it as complete.

```bash
read -r -p 'Verified newer Stable version without v: ' version
sudo /usr/local/sbin/lms-ce-update stable "$version"
sudo journalctl -u lms-ce-upgrade.service -n 80 --no-pager
curl -fsS http://127.0.0.1:5080/healthz
```

### Upgrade date-based CE releases

Use only an approved Stable release that explicitly supports your current CE build, architecture and database. The automatic transition supports the standard service account, systemd unit, data paths and original updater policy. For a system with a service-owned installation it requires an approved copy of your exact legacy package on the release origin. Custom layouts or missing approval require review. Do not override ownership checks.

Keep a separate console connection and an off-host backup of the whole installation, older releases, database directory, protection keys, configuration, service unit and SSH keys. Allow space for both applications, their downloads, service home files and a data snapshot. Provision the Stable verification key as described above. From the reviewed Stable source, check the installation and rollback files first. VERSION must contain the approved version without a leading v.

```bash
sudo ./scripts/upgrade-legacy-ce.sh --prepare
sudo /usr/local/sbin/lms-ce-update check-legacy "$(cat VERSION)"
```

Preparation adds a missing helper and reports the running version, processor, local health port, installed public fingerprints and required rollback file. It leaves the old update permissions in place. Repeat the report with `sudo /usr/local/sbin/lms-ce-update inspect`. On a service-owned legacy tree, `check-legacy` verifies the Stable download, database and original rollback package without stopping LMS. It uses temporary disk space. If any check fails, resolve the reported issue before proceeding.

To perform the approved migration during the maintenance window, run the following command. It repeats verification using fresh downloads, waits for the systemd job and reports a failure even when recovery succeeds.

```bash
sudo ./scripts/upgrade-legacy-ce.sh "$(cat VERSION)"
```

The command installs the signed-update helper. It verifies the Stable download and legacy rollback image before stopping CE. It takes a stopped-service backup, rebuilds the old release from the verified package, copies supported service home directories and release-local data, and replaces the old sudo rule with permission to run the channel updater. It never grants general sudo. A failed startup restores the previous version under root ownership. Development installations move to Stable without opting into Preview.

Keep the original tree in the root-only archive reported in the upgrade log until you have checked your data and retained a separate backup. This archive is not automatically pruned. Check system mounts and any storage migration errors before removing older files. The updater does not rewrite system mount entries.

## If interrupted

Ensure no upgrade is still running. Review the journal, then run `sudo /usr/local/sbin/lms-ce-update recover` and check the service and health URL. Keep off-host backups. Local snapshots under /opt/linuxmadesane/ce/.updates default to two. A root-managed /etc/linuxmadesane/update-retain file may contain a number from 1 to 5. Recovery can switch the application back on a compatible schema. It does not silently restore earlier data. Restoring a snapshot can erase everything written since that copy. Preserve current data and seek assistance if compatibility is unclear.

## Check your data after an upgrade or rollback

Sign in again with your usual method. Check the names, addresses and credential selections on the LMS, SSH, SFTP and Remote Desktop tabs. Test a known connection, check network access settings and confirm saved mounts still work. A healthy service alone cannot verify credentials.

When a compatible update fails its startup check the updater switches the application back and keeps the current database. Restoring a database snapshot is a separate recovery operation. It discards later changes from the active copy. Stop CE, save the newer data separately and restore the matching application, configuration, database, keys and referenced files together only if necessary.

## Desktop Assistant

If a Desktop Helper payload is supplied, use **Desktop Assistant → Setup** for graphical Linux hosts. Check the optional user service with `systemctl --user status linux-made-sane-desktop-helper.service`. Headless hosts do not need a graphical session.

## Virtualisation

KVM is optional. Set up virtualisation separately inside CE after checking hardware and network access. See [Virtualisation](VIRTUALISATION.md).
