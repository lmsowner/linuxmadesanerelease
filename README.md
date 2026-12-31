# Linux Made Sane Community Edition

## Release status and update channels

**[Latest Stable](https://github.com/lmsowner/linuxmadesanerelease/releases/latest) · [Release notes](CHANGELOG.md) · [Verify downloads](docs/RELEASES.md) · [Install and upgrade](docs/INSTALL.md)**

Linux Made Sane follows a continuous development and stable source publication model. This public repository contains the complete buildable source for the latest published Stable Community Edition. Each Stable release pairs a version tag with its matching binaries. Development, continuous integration and testing take place privately.

- **Stable — Recommended.** The default for everyday and production use. Use the tagged source and signed package for the same version.
- **Preview — Early access.** Optional compiled builds let you try upcoming changes. They can fail or change your data. Use a test system with a backup. Preview source may remain private until the functionality reaches Stable. The current Stable tag does not describe a newer Preview.

In **Updates**, choose your channel as an administrator. Read and confirm the warning and terms to opt into Preview. Check for updates and review the version before installing. Switching back stops further Preview offers. If Stable is older, keep the installed build until Stable catches up. See the [release policy](RELEASE-POLICY.md).

Linux Made Sane is a local-first Linux administration web app for managing hosts, terminals, files, services, shares, remote access, local Caddy reverse proxy routes, AI-assisted operations, media-library workflows, and local Linux desktop assistance.

[See what changed in each build](CHANGELOG.md) · [Virtualisation in the upcoming Preview](docs/VIRTUALISATION.md)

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

<a id="installation"></a>

## Install Stable

Use a trusted checkout of the [Stable release](https://github.com/lmsowner/linuxmadesanerelease/releases/latest) on a Linux system with systemd. [Install the trusted public keys](docs/INSTALL.md) first, then run from that release directory:

```bash
sudo ./install.sh --signed-version "$(cat VERSION)"
curl -fsS http://127.0.0.1:5080/healthz
```

For manual downloads, choose the [verified package](docs/RELEASES.md) matching your CPU. Signed packages target linux-x64 and linux-arm64. Check each manifest for additional architectures. For early access, use the Preview instructions in [Install and upgrade](docs/INSTALL.md) only when an approved Preview is available. A missing or invalid signature means stop.

## Build from source

Use Linux, the .NET SDK in [global.json](global.json), Node.js 26 with npm, Python 3 and flock. From the extracted release directory run:

```bash
./build.sh
./test.sh
```

See [Source](docs/SOURCE.md) for project commands and runtime guidance.

## Feedback and security

[Report a Stable bug, Preview problem, installation issue or feature request](https://github.com/lmsowner/linuxmadesanerelease/issues/new/choose). Preview users can also select **Send Preview Feedback**, review the information and submit it themselves. Remove private details and logs before sharing. [Report security problems privately](SECURITY.md). See [Contributing](CONTRIBUTING.md) for proposed changes.

## More Docs

- [Install details](docs/INSTALL.md)
- [Server email and update cleanup](docs/NOTIFICATIONS.md)
- [Security model](docs/SECURITY.md)
- [Release assets](docs/RELEASES.md)
- [CE source](docs/SOURCE.md)
- [Distro and Raspberry Pi testing](docs/TESTING.md)

## License

CE is source-available. From v2026.10.15.06.40, designated releases use the permanent Linux Made Sane licence. LMS Developer personally is the present licensor and LMS copyright owner.

Qualifying personal, homelab, educational, recognised non-profit and internal business use below US$1 million consolidated annual gross revenue is free. Professional is required at or above that threshold and for paid customer administration.

Desktop Assistant and the local Desktop Helper are included in Community Edition. Future Pro or Enterprise desktop work may add remote desktop help, team workflows, or managed support paths, but the local GUI-session helper is part of the CE baseline.

Paid hosted access and paid services for customers require Professional permission. Resale, commercial distribution and rebranding require separate permission under the licence.

Linux Made Sane is provided as-is, with no warranties, express or implied. You are responsible for how you install, configure, expose, and operate it, and you use it at your own risk.

Redistributions must retain copyright, license, trademark, and third-party notices.

See [LICENSE.md](LICENSE.md), [NOTICE](NOTICE), [COMMERCIAL-LICENSE.md](COMMERCIAL-LICENSE.md), [TRADEMARKS.md](TRADEMARKS.md), and [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md).

See [LICENSING.md](LICENSING.md) for the current policy, optional proprietary Portal boundary. One-off installation within a customer's internal IT function follows that customer's eligibility; ongoing commercial managed services require Professional.

System tools and right-click page/tab navigation: [navigation guide](docs/SYSTEM-NAVIGATION.md).
