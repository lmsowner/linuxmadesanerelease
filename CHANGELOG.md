# Linux Made Sane release notes

## Upcoming Preview · Virtualisation

- Manage local KVM machines, install Ubuntu Server from signed media and use private graphical or serial consoles. Review changes and check recent operations in Settings.
- Setup checks KVM and storage before keeping the services enabled. Direct LAN administration follows the existing LMS network rules, including for guest consoles.
- Follow setup progress and any rollback. Paste a direct image URL or enable AI to research operating systems beyond the catalogue, with live sources and hardware requirements.
- Choose CPU, RAM and disk space when selecting an installation. Reuse the saved size from the local image library.
- Remove unused VM downloads immediately or let LMS clean them up after 30 days. Attached media stays in place.
- Test SSH before saving a guest, browse files and prepare an Edge Gateway route linked to the machine.
- Docker and Home Lab are now under Virtualisation. Existing links still work.
- Create stopped-disk snapshots and separate recovery copies. Read the [setup, network and recovery guide](docs/VIRTUALISATION.md) before testing. A private switch now lets guests communicate with each other while blocking access to the host and other networks.

## Unreleased · signed Community Edition updates

### New features

- Choose Stable or opt into Preview in Updates. Preview builds include a feedback link.

### Improvements

- Review the offered version, release details and package size before installing.

### Performance

- Downloads stream to disk. Update checks do not require a new always-running service.

### Security

- Signed updates require a trusted key for the selected channel. The administrator must provision these keys before updating.

### Bug fixes

- Returning to Stable while running a newer Preview no longer offers an older install.

### Breaking changes

- Development is private. A previous Development selection does not opt you into Preview.

### Migration requirements

- Read the [migration steps](docs/INSTALL.md) before moving from a date-based build. Keep an independent backup of your data, keys and settings.

### Known issues

- Cross-schema rollback needs separate compatibility review. Stay on your current version if there is no verified recovery path.

## v2026.12.28.17.33

- The firewall table now fills its column. Service descriptions stay compact and show process names on hover. The interface rule editor keeps your selections while you add a list.

## v2026.12.28.17.25

- Restrict individual LMS web addresses with reusable allowlists and blocklists, including countries, continents and feeds. Test for two minutes before saving. SSH and other host services retain their existing rules.
- Review listening services in a searchable port and protocol list. Filter by server interface and select matching rows. The firewall preview explains the client address and keeps the way back to Quick check visible.

## v2026.12.28.15.34

- Security → Quick check groups Low, Medium and High recommendations and shows open ports, forwarding, saved package checks and vulnerability findings separately. A private gateway is shown as a hint about routing.
- Test sign-in, SSH and firewall changes individually with timed rollback. Review live firewall listeners alongside forwarding, DNSCrypt, SSH and proxy settings.
- Enrol verified LMS peers for optional certificate-pinned management checks. High can test outbound LAN isolation with selected peer exceptions and keep it until reboot.
- Repeated management authentication failures trigger temporary per-source limits. Ordinary page activity does not count towards these limits.

## v2026.12.27.22.48

- Edge Gateway shows service test progress and results on the service card. Failed checks expand automatically, and the latest report remains available in Diagnostics.
- Selecting an Edge Gateway tab now updates the address once and preserves other URL parameters.

## v2026.12.27.08.59

- After a server reboot request, LMS checks for a new boot every 10 seconds. The countdown stays in place while each check runs.
- Update checks show status immediately. Longer checks show a full-width activity bar inside the status panel. Installations and repairs still show reported progress.

## v2026.12.27.08.40

- Updates shows progress at the top of the status panel while a check, installation or repair is running. Package panels sit side by side when space allows.
- Vulnerabilities groups scanner controls, settings and results, with compact history and filter controls. Severity counts follow the open or resolved view.

## v2026.12.27.08.05

- Reboot server and Reboot now in Updates, and Reboot for the local machine in Hosts, keep a status dialog open during the restart. Once LMS confirms a new Linux boot, the page reloads and the usual sign-in rules apply.
- If the reboot cannot be confirmed, refresh the page to check the server. LMS never resends the reboot request automatically.

## v2026.12.27.07.54

- Tabs keep their fine outline at rest. A soft shadow highlights the tab under the pointer without shifting the row.

## v2026.12.27.07.43

- Networking → Messaging → Notifications now groups 141 rules into 16 searchable sections. Choose suggested settings by group or adjust each event. Existing plans keep their delivery choices. New categories start off on upgrades.
- Track backup and restore outcomes, service and container events, host health, scheduled tasks, security activity, file operations, networking, Workspace and more. Priority mail shares the existing hourly and daily limits.
- Selected tabs now use bold text and a light tint. Other tabs are transparent with regular text. All tabs stay the same height when switching.

## v2026.12.26.22.40

- Networking → Messaging now offers opt-in daily, weekly or monthly email summaries, with separate rules for service changes, host activity, low disk space and new or escalated vulnerabilities. Alerts are grouped, rate limited and sent only through verified Messaging. Preview the branded email and review recent activity before changing the schedule.
- Updates → Package Updates → Cleanup now lets you clear APT downloads and review unused kernel packages separately. LMS checks for a fallback boot image, protects the running and newer kernels, and checks the removal plan again before applying it.

## v2026.12.26.11.32

- DNSCrypt automatically loads resolvers and relays when you open the editor on an installed system. Saved selections remain visible while loading. Verified lists are cached for 15 minutes, with separate messages for failed downloads, filters and empty searches.

## v2026.12.26.10.14

- DNSCrypt can now serve devices on selected LAN and Tailscale addresses. LMS suggests allowed client networks, checks TCP and UDP listeners and shows the DNS addresses to copy into your devices. Existing loopback settings stay unchanged.
- The DNSCrypt editor groups network access and provider settings side by side. Search the public lists in a compact scrolling view and switch between resolvers and relays in Anonymized mode.

## v2026.12.26.09.46

- Proxy Servers fills the allowed client networks from selected LAN and Tailscale interfaces. Edit the list to keep manual restrictions or switch matching back on.
- Networking adds an optional local DNSCrypt proxy with direct and anonymized routing, searchable public resolvers and relays, automatic signed list updates, DNS testing and setup guidance. Existing DNS settings stay unchanged.

## v2026.12.25.09.53

- Proxy Servers now groups connection, listener and access settings. Choose multiple LAN or VPN addresses, or listen on all IPv4 interfaces with the existing client restrictions.
- Editing proxy credentials, certificates or access lists keeps the VPN gateway and other apps running. LMS lists affected gateways and apps before a binding change. Renaming a proxy leaves its listener running.

## v2026.12.25.09.14

- Application Workspace remembers the last window size for each Compatibility Mode app in your browser and fits it to the available screen when you reopen it.

## v2026.12.25.08.33

- Fixed an issue where Compatibility Mode could close just after opening an image-heavy dashboard. The isolated browser now streams large screen updates reliably, including after you resume an app.

## v2026.12.25.08.24

- Compatibility Mode now runs each web app session in a separate disposable Docker container. LMS downloads the browser image automatically on first use. Docker is required on the LMS host for this mode.
- Reopen the same application within five minutes in the same browser session to return to your page. Choose **End session** to discard it immediately. The existing access and session limits still apply.

## v2026.12.25.07.56

- Application Workspace now spots blocked live updates in Compatibility Mode when a dashboard uses a second service on the same device. Publishers can review the address, allow the service and reopen the app. Remove access later under Web apps without unpublishing the dashboard.

## v2026.12.23.13.52

- Compatibility Mode in Application Workspace now combines queued wheel movements and sends the latest view more frequently during scrolling and dragging. Slow connections keep at most two pictures in transit, so you see the current position sooner.

## v2026.12.23.13.37

- Select Browser Mode for a discovered web app directly in Application Workspace. LMS proxies the app in an isolated tab through your current LMS address without requiring an Edge Gateway route or a separate hostname.
- Switch existing web apps to Browser Mode from their tile or the Published web apps list. Saved modes, access rules and dedicated hostnames stay in place until you change them. Use Compatibility Mode for apps that need their original browser address or storage.

## v2026.12.23.13.15

- Switch a published web app between Compatibility Mode and Browser Mode from its tile or the Published web apps list. Review the change before saving it for everyone.
- If the app needs a dedicated HTTPS address, open a prefilled Edge Gateway draft and check the route again from Workspace.

## v2026.12.23.12.57

- Application Workspace now offers Browser Mode through a dedicated HTTPS Edge Gateway route. Open the app in a normal tab with its own cookies and a single-use launch from Workspace. Existing apps stay in Compatibility Mode until you switch them.
- Restored scrollbars in Compatibility Mode and improved wheel and touch scrolling inside applications.

## v2026.12.23.12.31

- Fixed published web apps freezing after the first few screen updates. Resizing reflows the app in its current session, preserves proportions and keeps clicks aligned.
- Use the compact Web app toolbar to go back, go forward or reload. F5, Ctrl+R and Cmd+R reload the app when the browser passes those shortcuts to Workspace.

## v2026.12.23.11.57

- Skip loading the service preview script on sign-in and setup pages. Edge Gateway keeps this script protected for use inside LMS.

## v2026.12.23.11.50

- Application Workspace now uses the same Find service dialog as Edge Gateway. Search saved services by name, address, port or network, then hover or focus to see a cached homepage preview and connection details.
- Use the same picker for additional services. Saved choices stay available while a scan runs.

## v2026.12.23.11.02

- Manage Web apps in Application Workspace without signing in again when you connect directly over a trusted LMS network. Portal access still requires sign-in. Each app keeps its own access policy.
- For temporary IP approval on a trusted network, choose which enabled LMS account receives requests.

## v2026.12.23.10.43

- In Application Workspace, use Web apps to publish a service discovered on the host, LAN, Tailscale or Docker. A private browser opens the original app address and shows the window through your existing LMS address.
- Choose Workspace access, LMS sign-in, MFA or passkey, passkey only, or temporary IP approval. The app keeps its own sign-in. Install Chromium previews in Edge Gateway if the browser is missing.

## v2026.12.23.10.14

- Six-digit sign-in and setup codes advance automatically through the boxes, including behind Edge Gateway. Paste a full code into any box, with or without spaces or hyphens.

## v2026.12.22.15.54

- Fixed the missing penguin on Tux Lab, Tux Academy and Code Club sign-in pages through Edge Gateway. The browser tab icon also loads before sign-in.

## v2026.12.22.15.40

- Choose a login design in System → Appearance. There are 16 new designs for education, home labs and professional use. LMS Classic remains the default.
- Organisation owners and administrators can set a logo, display name, welcome message and accent colour for licensed machines in Portal → Customer account → Branding.
- Edge Gateway → Share token shows each destination’s saved token and gateway status. Review the warning before replacing a token or sharing when the status is unknown.
- About now lists changes by build. Setup examples use documentation addresses and generic hostnames.
