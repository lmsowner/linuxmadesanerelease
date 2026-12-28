# LMS Active Defence

Open **Security → Active Defence** and use the **Monitoring on / off** switch at the top. The setting applies to this machine, takes effect without restarting LMS and survives upgrades. Monitoring starts enabled by default.

- **Off** stops new journal reads, traffic sampling, baseline checks, automatic alerts and automatic containment. The Portal cannot request new SSH journal evidence while monitoring is off. Existing rules, recovery timers and saved history remain in place. You can still release active blocks.
- **On** resumes with the latest completed minute. LMS skips missed minutes and flags gaps in coverage. The **Monitor** policy still collects events. **Protect** and **Lockdown** can also take action according to the saved policy.

If the web console is unavailable, an administrator can stop further observations by creating the empty file `active-defence.off` beside the LMS database. With the standard CE data directory, run `sudo touch /var/lib/linuxmadesane/ce/active-defence.off`. Use the switch to turn monitoring back on. An existing bounded read can take a few seconds to end. This option requires a version of LMS with the monitoring switch.

LMS allows one Active Defence journal reader at a time and limits each read to three seconds with a one-second termination grace period. If Linux reports full I/O stalls for at least 25% of the last ten seconds on average, **Paused · high disk I/O** appears. LMS checks again every 15 seconds. An incomplete observation cannot trigger automatic containment.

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

## Reading an observation

The local view opens on alerts awaiting review in the last hour. Observations with the same risk and source share one row. Up to five alerts appear initially, with high severity first. Use **Show details** for timing and actions or **Show more alerts** for the rest. Repeated SSH failures, failures from several addresses and denied sudo authentication warrant investigation. Routine changes to files, keys and listeners stay out of the alert list. If LMS observes that any local user can write to the main SSH daemon configuration or sudoers file, it raises a specific alert, including on the first scan. A later change to the same unsafe file does not reopen the alert unless safe permissions were observed in between. A listening socket alone does not establish public reachability. Open **Review CVE exposure** for the saved scanner assessment of network-related package advisories.

Every five minutes LMS checks its managed SSH key directory, conventional local authorised key paths, privileged local account membership, SSH configuration, sudo configuration, UFW configuration and listeners. The first successful snapshot establishes a baseline. An LMS-managed key change can be annotated with a concurrent saved account edit. This timestamp correlation does not identify the author of every file change. Nonstandard home directories, external directory accounts, SSH certificates and custom authorised-key commands require separate review.

The journal reader recognises standard OpenSSH records and SSH jail events when Fail2ban sends them to journald. Existing security engines continue to operate. Partial coverage means that data was incomplete or capped. A stale observation, offline machine or unreadable journal warrants checking the collector. None establishes a clean bill of health or proves compromise.

## Enabling local protection

1. Open **Local containment policy**. Enter the actual management source addresses or CIDRs and recovery TCP port. Keep a connection open from a trusted source to that port.
2. Enter the source ranges eligible for containment and the protected SSH port. Protect can cover broad source ranges. Individual exclusions always take precedence. Lockdown ranges must be disjoint from management networks. Enter any additional protected service ports. Check the addresses as seen by the host, including management proxies and VPNs.
3. Choose **Protect**, enter the temporary block duration and select **Apply policy**. Use **Increase repeated blocks** to double successive durations for an address within 24 hours, up to the configured maximum. **Extend** adds one base duration within the same limit. Each complete, current observation can trigger up to two source-specific temporary blocks on the configured SSH port. LMS requires active UFW and systemd. It checks established connections, local addresses, trusted LMS networks, the recovery path and the local policy. A refusal appears in the journal.
4. For emergency containment, select **Lockdown** and explicitly list non-essential inbound TCP ports. **Start 2-minute lockdown trial** limits those ports for the configured source ranges. Verify access, then select **Keep lockdown**. Confirmed containment persists until **Release**. The automatic trial threshold defaults to zero. When enabled, it requires the configured number of distinct SSH failure sources in each of two complete consecutive minutes.
5. Use **Release** to recover. LMS checks the live socket owner, configured LMS listener ports and enabled Edge Gateway target ports before containment. The independent systemd timer expires temporary blocks and unconfirmed trials even if LMS exits. If the UI is unavailable, a Linux administrator can inspect and release an owned action from the console.

```sh
sudo python3 -I /var/lib/lms-active-defence/recovery.py status
sudo python3 -I /var/lib/lms-active-defence/recovery.py remove ACTION_ID
journalctl -t lms-active-defence
```

Each action has a unique UFW application profile. LMS records recovery intent before adding rules, verifies the installed profile and checks recovery connectivity again. Existing UFW rules stay in place. This release covers host INPUT traffic on explicit TCP ports. Routed Docker traffic, outbound traffic and the contents of a compromised service require separate investigation.

## Portal and investigation

The **Active Defence** tab on the Portal dashboard shows telemetry for eligible registered Pro and Enterprise machines. Organisation owners see their estate. System administrators can select an organisation. Select a group or machine and a time range to inspect observations, monitoring freshness, correlated SSH sources and the last reported blocks. **Mark as reviewed** acknowledges matching observations on that machine through the selected time. New matching activity appears for review. Acknowledging an alert makes no change to the machine.

Portal block approval requires an explicit selection of machines and **Allow approved Portal blocks** on each local policy. Each machine checks its own recent SSH evidence and management exclusions before applying the rule. Portal deduplicates approvals per machine and source and caps them at eight per organisation per ten-minute interval. Approval and outcome are audited. A missing reply means the result needs checking on the machine.

**Fleet protection policy** lets an owner authorise a fixed machine selection, source CIDR, exclusions, duration and action limit. A policy can run for up to seven days. Two selected machines must independently report the source within ten minutes. Revoking the policy stops new approvals. Existing blocks keep their local expiry.

**Explain with AI** opens the existing AI conversation flow to explain the incident and recommend remediation with a validated event type, count, source and timestamp. The investigation starts in Observe mode with tools disabled. Raw journal messages, SSH credentials and key contents are excluded.

## Operating limits

The default local threshold is five failures in one minute, or five distinct sources with at least five failures in total. Configure `ActiveDefence:FailureThreshold`, `ActiveDefence:DistributedSources` and `ActiveDefence:SuppressedSources` through existing application configuration. Set `ActiveDefence:ExpectedPrivilegedSources` to identify privileged SSH logins outside approved CIDRs. Routine successful SSH logins, including root logins, stay in the SSH journal. Active Defence reports a successful privileged login only when its source falls outside an explicitly configured expected network list. Individual failures below the local threshold remain available for fleet correlation. `ActiveDefence:AlertEmail` selects an enabled local account that has previously signed in. High severity and containment failures can trigger one email per hour via the existing mail service.

LMS reads forward through up to 4,096 system journal records per minute, processes up to 512 relevant entries and keeps up to 24 distinct signals per minute. Default local retention is seven days, configurable from one to 30 with `ActiveDefence:RetentionDays`. The Portal default is 30 days. The connector sends at most six event-bearing minutes per request over its existing authenticated connection. A long outage can outlast local retention. The Portal shows last observation and synchronisation state. Polling normally takes about a minute and slows when the fleet is backlogged. The local table shows the newest 120 minutes containing actionable alerts. The Portal evidence table shows the newest 200 records in the selected scope.

Run `scripts/tests/test-active-defence-ufw.sh` on a disposable Docker-capable test system to exercise real UFW, systemd rollback after process death, protected SSH access and manual lockdown recovery.

## Failed SSH sign-ins in Portal

Open **Active Defence → Failed SSH sign-ins**. Each row groups a target machine, source IP, attempted account and authentication method over the selected period. A source port identifies the remote client port. The two UTC times show the earliest and latest observed failure for that group. “Invalid user” means OpenSSH explicitly reported an invalid username. “Password rejected” records an authentication outcome. OpenSSH does not record the submitted password.

The machine extracts structured fields from root-owned SSH journal entries. At most eight account/method samples per source per minute travel over the existing connector. Unattributed attempts retain their counts. The Portal also reports countries for previously retained IPs. An updated connector can recover a recent missing minute from the machine’s retained journal. Organisation owners can open **Show activity** and select **Retrieve missing sign-in details** on older observations. Rotated journals and older add-ons can leave the username unavailable.

IP geolocation by [DB-IP](https://db-ip.com/). The Portal downloads [DB-IP Country Lite](https://db-ip.com/db/download/ip-to-country-lite) monthly, under [CC BY 4.0](https://creativecommons.org/licenses/by/4.0/), and looks up addresses locally from one memory-mapped database alongside Portal storage. Refresh failures retain the last usable database. Location estimates describe the source address, which can be a VPN exit. Private or reserved addresses are labelled explicitly.

## Network threat protection

Open **Security → Active Defence → Network threat protection**. The default samples the host’s connection-tracking table once a minute. Selecting **Use firewall hooks** adds packet observations. Choose **Block and monitor** independently for inbound, outbound or forwarded connections and select **Apply policies** to enforce that direction. The existing Active Defence SSH protection mode is a separate control.

Inbound identifies external sources contacting this host. Outbound identifies software on this host contacting a listed destination. Forwarded covers traffic routed through this host, including bridge containers. Replies to connections initiated in the opposite direction are excluded. Host-network containers appear under outbound. Passive sampling uses the original and translated reply tuples to distinguish local listeners from forwarded destinations.

A passive established connection is reported as permitted. An observed attempt at a firewall hook might be denied by a later rule. Blocked means the LMS rule issued a drop. Counts measure sampled observations. Short-lived connections may end between samples. Hook logs have rate limits and the observer caps each minute at 96 distinct tuples. Firewalls can discard traffic before the LMS hook. Coverage, last observation, feed status and time filters are visible in the dashboard.

**Investigate an outbound alert.** Open **Details** to see the endpoints, action, connection state, classification, confidence and source. PID, executable, UID, service and container are shown where the host can identify them. The current socket owner may disappear before attribution. The saved vulnerability assessment is checked only for CVEs explicitly associated with the matching indicator. It shows confirmed package findings and matching non-loopback listeners where the scanner has that evidence. A stale assessment is labelled. Review incidents and open the existing read-only AI investigation from Active Defence. An outbound alert identifies a possible compromise.

### Intelligence and retention

LMS downloads the seven-day attacker CSV from OffSeq, deduplicates networks, filters non-public and overbroad ranges, expires observations and derives enforcement eligibility. Shared exits and reconnaissance receive conservative treatment. Blocking requires a recognised attack class or an explicit CVE as well as the confidence threshold. OffSeq honeypot observations describe the source’s activity. High-confidence command-and-control, malware and cryptomining classifications can come from separately curated local intelligence. OffSeq Mirage data © OffSeq, used and adapted under CC BY 4.0. [OffSeq Mirage and data licence](https://github.com/offseq/mirage-feed#license) · [CC BY 4.0](https://creativecommons.org/licenses/by/4.0/)

| Configuration | Behaviour |
|---|---|
| `ActiveDefence:MirageRefreshHours` | Defaults to 24 hours, configurable from 1 to 168. Conditional requests preserve bandwidth. Failed refreshes retain valid unexpired records and retry in an hour. |
| `ActiveDefence:LocalIndicatorFile` | Optional administrator-managed JSON file. Changes are checked every minute. Use origin `Local observation` for independently sourced evidence and `OffSeq Mirage` for copies of that feed. Copies do not increase corroboration. |
| `ActiveDefence:RetentionDays` | Defaults to seven days locally and 30 in Portal, configurable from one to 30 days. |
| `ActiveDefence:NetworkHistoryMiB` | Local detailed traffic budget, 32 MiB by default. Housekeeping trims the oldest samples every 15 minutes. SQLite reuses freed pages. |
| `ActiveDefence:NetworkManagementRanges`, `ActiveDefence:NetworkManagementPorts` | Additional management paths to protect. Include nonstandard management and recovery endpoints before enabling enforcement. |
| `ActiveDefence:UsePortalFeedCache` | When true, an entitled connected host can request the checked Mirage snapshot through its authenticated connector. An unchanged revision transfers zero indicators. Changes since the preceding cached revision transfer as updates and withdrawals. Older revisions receive a paginated snapshot. Direct upstream refresh remains available during disconnection. |

Local records use `Network`, `Provider`, `Category`, `Confidence` (0–100), `First`, `Last`, `Expires` (Unix seconds UTC), `Cves` (an array) and `Enforce`. A record may live up to seven days from its last observation. Allowed categories are Honeypot activity, Command and control, Malware, Cryptomining and Malicious endpoint. Enforce requires confidence of at least 85. Use public IPv4 prefixes of /24 or narrower and global IPv6 prefixes of /64 or narrower. The dashboard always applies the current expiry even when an upstream provider is unavailable.

| Candidate feed | Integration decision |
|---|---|
| [IPsum](https://github.com/stamparm/ipsum) | Aggregates third-party lists. Commercial redistribution rights and independent provenance of its inputs still require verification. |
| [FireHOL](https://github.com/firehol/blocklist-ipsets) | Each upstream list needs its own licence and overlap review. |
| [HoneyLabs](https://honeylabs.net/feed/exploiters.txt) and [NetAPI](https://netapi.com/api2/netapi-compromised-ips.txt) | Text endpoints responded. Commercial reuse and redistribution terms remain unverified. |
| [SANS ISC](https://isc.sans.edu/feeds.html) | The DShield block-list attribution includes a non-commercial restriction. A commercial grant for this use remains unverified. |

### Firewall recovery

Kernel observation requires Linux nftables, working kernel logging and privileges through the existing LMS command runner. The eligible kernel backend includes iptables-nft, UFW and Docker bridge filtering. Legacy iptables enforcement is unsupported. Passive monitoring requires conntrack tools. Coverage failures appear in the panel.

LMS checks and atomically replaces its own marked `inet lms_network_threat` table. A name collision is refused. Trusted peers, configured exceptions, loopback, Tailscale and recognised management paths are protected. Firewall drops expire in the kernel within three minutes unless renewed by LMS. An individual indicator can expire sooner. An explicit policy survives restarts. New attempts from a listed source may be blocked on SSH and web ports. Existing sessions to recognised management listeners, trusted peers, the system’s configured resolvers and its gateways are protected. Include custom recovery paths in the trusted ranges.

For emergency recovery from the local console, run `sudo touch /etc/linuxmadesane/disable-network-threat`. The running observer removes its owned table on reconciliation. If LMS has stopped, its enforcement leases expire independently. Use **Disable network protection**, then remove the marker when ready to configure protection again. Existing UFW, Docker and administrator tables retain their configuration.

### Portal and optional contributions

The fleet dashboard shows observation freshness, per-machine policies, incident evidence, critical destinations and destinations contacted by multiple machines within the selected organisation. High-priority and critical outbound alerts use the existing local alert recipient. Critical Portal emails are queued for verified organisation owners and grouped by machine and hour. Changes to an individual machine require management entitlement, an authorised Portal administrator and local opt-in. Enable firewall hooks locally before requesting blocking through the Portal.

Community contribution defaults to off. A participating connector submits up to eight recently repeated public SSH attack sources. Submissions contain IP addresses only. A rotating protected secret allows the Portal to count each organisation once per address per day without storing identities with votes. The candidate view requires at least three organisations. The Portal prunes staging data after the current and two preceding UTC days. Community candidates have no enforcement effect.

### Isolated Linux test

The fixture needs a disposable Docker environment with network namespaces and nftables. It starts without an external interface and creates temporary namespaces within the container. It exercises real IPv4/IPv6 packets, inbound/outbound/forwarded policy, DNAT, exceptions, independent kernel expiry, UFW coexistence, ownership checks and recovery.

```sh
docker build -t lms-network-threat-test tests/integration/network-threat
docker run --rm --privileged --network none -e PYTHONDONTWRITEBYTECODE=1 \
  -v "$PWD:/src:ro" lms-network-threat-test python3 /src/tests/integration/network-threat/kernel.py
```

### Named address lists

Open **Security → Address lists → Add list**. Give the list a short alias and enter one IPv4 or IPv6 address or network per line. Choose a suggested source or enter a custom public HTTPS text-file URL. The six suggestions cover SSH attacks, web login attacks, multi-source reputation, intrusion reports and compromised hosts. Each suggestion links to the publisher. Review its coverage and terms for your use. The machine fetches the list directly when you save it. Manual entries stay in place when imported entries change.

Choose **Countries** or **Continents** to include their registered IPv4 and IPv6 networks. Search by name or two-letter code. Locations, manual addresses and a blocklist feed can share one alias. Matching any one of them is sufficient. For example, choose Europe and Australia, enter an office CIDR and save. An address matches if it belongs to Europe, Australia or the office network. Adding a country already in a selected continent does not count its ranges twice.

LMS downloads a single [IPverse country allocation snapshot](https://github.com/ipverse/country-ip-blocks) over HTTPS when locations change or you refresh. Only locations with separate allocation data are offered. LMS checks addresses locally. Registration does not prove physical location or identity, particularly for VPNs and shared networks. Check the selection with **Log only** before allowing or blocking large regions. **Allow** exempts matching addresses from list and threat blocks. It does not block everyone else.

Use **Refresh now** to reload the selected sources, or choose **Daily** for automatic updates. Failed imports keep the last saved list and its traffic rules. Location data uses the same public network restrictions as text feeds. LMS combines adjacent ranges only where no extra addresses would match. The combined machine limit below still applies. Reduce the selection if it exceeds the limit.

**Scheduled refresh** offers Manual only, Hourly, Daily, Weekly and Monthly. Saving a frequency creates a task named **Refresh address list · <alias>** in **Scheduled Tasks**, where you can adjust the time, pause the task, run it or read its log. The table shows the schedule and last successful import. Previously enabled daily refreshes migrate to daily tasks during upgrade. Removing the URL or deleting the list removes its task. A failed, empty or malformed download keeps the last successful import.

Lists start with every traffic direction off. Save the desired actions and select **Enable traffic rules** if firewall hooks are paused. The same hooks are managed in **Active Defence → Network threat protection**. Configure a trusted management range before enabling blocking. Choose **Log only**, **Block**, **Allow** or **Off** separately for inbound, outbound and forwarded traffic. **Recent matches** shows up to 80 rate-limited kernel records from the last day. Allow exempts that peer from the LMS network threat and list rules. UFW and Docker still apply their own rules. Named list rules use the existing kernel leases, backend checks and emergency disable switch.

In an **Edge Gateway** route, open **Access restrictions**, select the alias and choose **Allow list** or **Block list**. Block matches take precedence. A missing referenced alias denies access. An alias used by a route must be detached before deletion. Route matching resolves the saved alias on each access check. Route restrictions also work with host traffic actions switched off.

Text feed limits per file are 4 MiB and 32,768 unique public networks, with a floor of /8 for IPv4 and /24 for IPv6. A machine supports 32 lists and 65,536 entries in total. Internet imports use HTTPS on port 443 and validate the actual destination address. Use customer-approved sources with appropriate terms.

### Responding to an SSH source

In Portal **Active Defence → Failed SSH sign-ins**, open **Show activity** beside a source to see the machine, account, method, count and UTC times. A recent source offers **Block IP**, **Block range**, **Block country** and **Block region** where its location is known. Region means continent. Actions affect SSH on the selected machine for its configured block duration. On that machine, select Protect and allow approved Portal blocks. Expanded scopes require the separate local policy switch. Country and continent scopes require nftables and a current signed [IPFire Location database and Python bindings](https://www.ipfire.org/location/install). LMS compares the local classification with the Portal estimate before applying the rule. Management exceptions remain effective. Review or release an action in local Active Defence.

Under **Monitoring coverage → machine → SSH approval window**, an organisation owner can temporarily hold new SSH connections from unfamiliar addresses within the locally authorised source ranges. **Approve SSH source** requires a Portal passkey or verified email sign-in within the last ten minutes and admits one exact IP for up to ten minutes within that window. Normal SSH credentials are still required. Configure the machine’s existing `ActiveDefence:AlertEmail` and mail delivery to receive rate-limited notifications for blocked attempts. The window expires after the local block duration; use the trusted management path or release it locally for earlier recovery.
