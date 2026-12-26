# Linux Made Sane release notes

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
