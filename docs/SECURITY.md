# Security Model

Linux Made Sane is a local-first Linux administration and automation app. It can run terminals, execute runbooks, manage services, patch systems, manage shares, and operate on files. That is powerful by design.

## Quick security check

Open **Security → Quick check → Run security check** before exposing LMS to the internet and after changing network or account settings. The check reads this host on demand. It does not change rules, sign you out, probe remote systems or send a report to the Portal.

An active interface with a public IPv4 or IPv6 address automatically makes this host public-facing for the checklist. Otherwise select **Internet access through NAT or forwarding** if an upstream firewall, router or cloud gateway forwards internet traffic to this host. An inactive or permissive firewall and missing inbound blocking warrant **Attention** on a public-facing host and **Review** otherwise. Unreadable firewall status stays **Unknown**. This setting only affects the checklist.

**Attention** identifies a setting to investigate first. **Unknown** means the check lacked dependable evidence. **Review** needs a decision about intended access. **Checked** applies only to the named condition. Choose **Open** beside a result to inspect its settings. Return and run the check again after any changes.

- **Firewall and ports** — Check UFW status, incoming and routed defaults, active allowances and local TCP/UDP bindings. A binding can be private. A container, upstream gateway or tunnel can also expose a service independently.
- **SSH Server** — Review the service and global login settings, including root, password, empty password, key and keyboard-interactive access. Verify account-specific rules and a working recovery path before restricting login.
- **LMS sign-in** — Review the current session and all enabled network rules permitting direct access. Enrolling a passkey or authenticator does not remove a sign-in bypass. Check alternate sign-in and recovery methods separately.
- **Traffic protection** — Check inbound policy for local services and relays, and forwarded policy for routed traffic. The check counts block-eligible feed entries and populated blocklists. A monitoring observation within five minutes is supporting evidence only. Review management exceptions, allow lists and enforcement separately.
- **Forwards and Edge Gateway** — Expand the results to review relay destinations, SSH tunnels, route authentication and explicit gateway blocklists. Verify protection on each destination and any direct path around the gateway.

This checklist cannot certify internet reachability, effective end-to-end filtering or mandatory MFA on every sign-in path. Keep an independent recovery session available while changing access controls.

## Runner Access

The installer creates a dedicated `linuxmadesane` service account for running the web service and owning LMS data.

For the local machine, the installer also prepares localhost SSH automation by default:

- creates a dedicated `linuxmadesane-runner` account
- creates key-based localhost SSH access for LMS-managed terminal and automation workflows
- uses `/var/lib/linuxmadesane/runner/workspace` as the default writable working directory
- enables non-interactive local sudo for LMS automation unless disabled

This is intended to make a fresh Community install usable without asking for a QR code, password prompt, or manual localhost credential setup.

Disable those behaviours during install when you want to configure access manually:

```bash
curl -fsSL https://www.linuxmadesane.com/install.sh | sudo bash -s -- --no-local-ssh
curl -fsSL https://www.linuxmadesane.com/install.sh | sudo bash -s -- --no-local-sudo
```

For remote managed hosts, use deliberate key-based access. Avoid shared human passwords, avoid broad root credentials, and only grant passwordless sudo where you are comfortable allowing LMS to automate privileged work.

sudo-marked LMS runbooks use non-interactive sudo. If the runner account is not allowed to elevate without a password, the operation should fail clearly instead of hanging on a password prompt.

## First sign-in and local recovery

Every manual installation from a privileged Linux terminal, including a reinstall, ends with a setup code in the form `XXXX-XXXX` and a new authenticator QR. Open the HTTPS **/setup** address printed by the installer. Enter either the eight-character code or the current six-digit number from the scanned QR. LMS verifies the number in the browser. Keep both credentials private.

The pair is valid for ten minutes by default. The first successful sign-in consumes both methods. Ten rejected attempts lock the pair. Another console installation replaces the previous pair and its setup session. Unattended updates do not issue setup credentials. To issue another pair locally, run:

```bash
sudo /usr/local/sbin/linux-made-sane-installation-admin console-setup
```

On a fresh system, the temporary Installation Administrator can administer LMS for up to 24 hours. Linux operations use the configured SSH runner and its existing permissions. Create a permanent administrator, sign in with that account, then select **Retire Installation Administrator** under **User Credentials → LMS Accounts**. Retirement revokes the identity and its sessions. On a machine with a retired installation identity, or existing permanent accounts and no installation identity, a manual reinstall provides a separate ten-minute recovery session. Permanent accounts and their authenticators are preserved.

## Desktop Assistant Helper

The Desktop Assistant helper runs inside the signed-in Linux graphical session. It lets LMS reason about GUI-session details that the background service cannot reliably see, such as X11 or Wayland state, keyboard layout, monitor layout, and desktop settings.

The installer writes a systemd user service and an XDG autostart file, but the helper is still bound by LMS authentication and approval rules:

- tray launch opens the local LMS web UI and does not bypass sign-in
- tray launch uses local, short-lived launch tickets with a short duplicate-request grace window for browser retries
- non-local or bad-host launch attempts are rejected
- missing or stale local launch tickets cannot supply a return URL and only fall back to the normal Desktop Assistant route
- the helper is not an arbitrary shell command channel
- desktop-changing actions must be explicit LMS actions with approval, fixed arguments, timeout handling, and audit history

Use `--no-desktop-helper` or `LMS_INSTALL_DESKTOP_HELPER=false` during install when the machine should not run the GUI-session helper.

## Caddy And Edge Gateway

The Community installer can install Caddy because LMS uses it for local reverse proxy routes and Edge Gateway publishing.

Basic Caddy routes under Integrations > Caddy are routing rules, not an authentication layer. A hostname route or port-forward route can expose an internal service if the source address and network boundary allow it.

- prefer private or tailnet source addresses for port-forward routes
- review generated Caddy blocks before reloading or restarting Caddy
- use Edge Gateway or another identity layer when a route needs MFA/passkey protection
- configure and test LMS messaging before relying on email MFA codes or login links; unknown email addresses must receive the same generic check-your-inbox response to avoid account discovery
- avoid putting admin tools behind a basic Caddy route without separate access control

## Credential Handling

LMS should keep credentials in protected secret storage and out of logs. Do not place API keys, private keys, OTP secrets, passwords, database files, or local configuration in the public release repository.

## Public Repository Boundary

This public repository is for the Community Edition source subset, public docs, and release-channel metadata. Do not publish the public website project, Pro/Enterprise packages, portal packages, license secrets, private manifests, local configuration, databases, credentials, or proprietary implementation details here.
