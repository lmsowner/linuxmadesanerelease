# Linux Made Sane Community Edition

This repository is the public Community Edition release and documentation surface for Linux Made Sane.

Linux Made Sane is a local-first Linux administration web app for managing hosts, terminals, files, services, shares, remote access, local Caddy reverse proxy routes, AI-assisted operations, media-library workflows, and local Linux desktop assistance.

[See what changed in each build](CHANGELOG.md)

## Login designs

Open **System → Appearance** to preview designs by audience. Choose a design and select **Save design**. This sets the sign-in page for everyone on this machine. Choose **LMS Classic** to return to the original look.

On licensed machines, an organisation owner or administrator can manage the logo, name, welcome message and colour in **Portal → Customer account → Branding**. Select **Use each machine’s design** to restore the local settings. Machines check for changes every five minutes. Branding leaves sign-in methods unchanged.

## SFTP server and application API

[Set up the SFTP server, provision customer accounts and integrate file imports](docs/sftp-server/README.md).

## Current Highlights

- guided SSH hardening, key setup and authenticator-based two-factor configuration
- editable UFW firewall rules with source controls and rollback safeguards
- outbound Mail Relay for applications and legacy devices, including DKIM, SPF, DMARC, Cloudflare DNS, queues, logs and test delivery
- Edge Gateway publishing through Cloudflare Tunnel and Caddy with passkey, authenticator and email access choices
- local server configuration summaries across networking, containers, firewall, shares, SFTP and LMS modules
- terminals, runbooks, scheduled work, file previews, shares and SFTP administration
- optional operator-reviewed AI assistance with cloud or local providers

Current Community downloads are served by the public website:

```text
https://www.linuxmadesane.com
```

Public links:

- Website: https://www.linuxmadesane.com
- Public Community Edition repository: https://github.com/lmsowner/linuxmadesanerelease

Do not put the public website project, Pro/Enterprise packages, portal packages, private manifests, license secrets, private configuration, databases, credentials, or proprietary implementation details in this repository.

## Quick Install

On a Linux machine with systemd:

```bash
curl -fsSL https://www.linuxmadesane.com/install.sh | sudo bash
```

Short link:

```bash
curl -fsSL https://bit.ly/4tCQKCN | sudo bash
```

Then open:

```text
http://127.0.0.1:5080
```

Re-run the same install command to update an existing Community install in place.

Uninstall:

```bash
curl -fsSL https://www.linuxmadesane.com/install.sh | sudo bash -s -- --uninstall
```

Remove app, data, and config:

```bash
curl -fsSL https://www.linuxmadesane.com/install.sh | sudo bash -s -- --purge
```

For a different port:

```bash
curl -fsSL https://www.linuxmadesane.com/install.sh | sudo bash -s -- --port 5095
```

## What The Installer Does

- detects `linux-x64`, `linux-arm64`, or `linux-arm`
- downloads the current matching CE tarball from `https://www.linuxmadesane.com`
- installs to `/opt/linuxmadesane/ce`
- stores data in `/var/lib/linuxmadesane/ce`
- writes config to `/etc/linuxmadesane/ce/service.env`
- creates and manages the `linux-made-sane.service` systemd unit
- installs useful host packages on apt-based systems unless disabled
- installs and starts Caddy for local reverse proxy and Edge Gateway workflows unless system package installation is disabled
- configures localhost SSH access for LMS automation unless disabled
- creates a writable local runner workspace for terminals, files, runbooks, and scheduled jobs
- installs the Desktop Assistant helper for signed-in Linux GUI sessions unless disabled
- installs the local update helper used by LMS-managed updates
- stops an existing service before replacing files during an update
- prints a short-lived lost-access recovery URL/code so a sudo SSH user can recover web access

## Supported Linux Builds

Release assets are published as self-contained tarballs for:

- `linux-x64`
- `linux-arm64`
- `linux-arm`

The installer detects the runtime ID from `uname -m`. Override it with `RID=linux-arm64` or `RID=linux-arm` when testing unusual Raspberry Pi or distro images.

## Source

This repository contains the public CE source subset needed to build the Community app. See [CE source](docs/SOURCE.md).

Build from source:

```bash
dotnet build src/LinuxMadeSane.Web/LinuxMadeSane.Web.csproj
dotnet build src/LinuxMadeSane.DesktopHelper/LinuxMadeSane.DesktopHelper.csproj
```

## More Docs

- [Install details](docs/INSTALL.md)
- [Server email and update cleanup](docs/NOTIFICATIONS.md)
- [Security model](docs/SECURITY.md)
- [Release assets](docs/RELEASES.md)
- [CE source](docs/SOURCE.md)
- [Distro and Raspberry Pi testing](docs/TESTING.md)

## License

From v2026.10.15.06.40, designated releases use the permanent Linux Made Sane licence. LMS Developer personally is the present licensor and LMS copyright owner.

Qualifying personal, homelab, educational, recognised non-profit and internal business use below US$1 million consolidated annual gross revenue is free. Professional is required at or above that threshold and for paid customer administration.

Desktop Assistant and the local Desktop Helper are included in Community Edition. Future Pro or Enterprise desktop work may add remote desktop help, team workflows, or managed support paths, but the local GUI-session helper is part of the CE baseline.

A separate commercial agreement from LMS Developer is required for hosted, MSP, SaaS, white-label, resale, or third-party managed-service use.

Linux Made Sane is provided as-is, with no warranties, express or implied. You are responsible for how you install, configure, expose, and operate it, and you use it at your own risk.

Redistributions must retain copyright, license, trademark, and third-party notices.

See [LICENSE.md](LICENSE.md), [NOTICE](NOTICE), [COMMERCIAL-LICENSE.md](COMMERCIAL-LICENSE.md), [TRADEMARKS.md](TRADEMARKS.md), and [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md).

See [LICENSING.md](LICENSING.md) for the current policy, optional proprietary Portal boundary. One-off installation within a customer's internal IT function follows that customer's eligibility; ongoing commercial managed services require Professional.

System tools and right-click page/tab navigation: [navigation guide](docs/SYSTEM-NAVIGATION.md).
