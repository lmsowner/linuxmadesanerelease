# Server email and update cleanup

## Set up a quiet inbox

1. Open **Networking → Messaging → Email delivery**. Enable a provider, save it and send a test. A successful test verifies the sender. Editing the provider pauses notifications until the next successful test.
2. In **Notifications**, enter one address or a distribution list. Choose a daily, weekly (Monday) or monthly (first day) summary and a time in the server's time zone. The default is daily at 08:00.
3. Expand a group or search for a module or event. Each rule has a suggested setting. **Off** stops recording the event, **Summary** counts it for the next report, and **Alert + summary** also makes it eligible for an early email. Start with the suggestions, then adjust individual events. **Use recommended**, **Summary only** and **Turn group off** change the whole group. These buttons are hidden while a search shows only part of a group.
4. Use **Preview email** to see the selected activity period. Empty periods use labelled examples. The preview never sends email. It uses the host's current login brand, including any Portal-managed organisation name and accent. A personal browser palette only affects that browser.
5. Turn on **Enabled** and save. Disabling notifications or changing the recipient clears pending mail and local notification history.

LMS groups alerts by server on a one-minute check. It attempts at most one alert per hour and defaults to two per rolling 24 hours. Set the limit from one to six. Identical events are suppressed for 24 hours. The next summary includes repeats and events over the limit, including counts of events already alerted. Empty summaries are skipped. Missed periods produce one catch-up summary. Delivery failures retain pending activity and delay attempts for at least one hour. Sign-in mail and any separate service watchdog emails keep their own rules.

**Server activity** shows the current day or the last 7 or 30 calendar days. The local history keeps up to 31 daily totals with up to five examples per category. An email can contain the hostname, service names, short Docker container IDs and CVE identifiers. For sensitive actions, LMS reports the type, count and last check time. It omits user identities, file paths, credentials, command output and audit details. Choose recipients accordingly.

- Service monitoring compares systemd snapshots. It observes running services, stops, failed units and recoveries. Changes entirely between checks may be missed.
- Host activity includes reboots, LMS restarts, requests to reboot Linux and low root disk space. Disk warnings start below 10% free and clear at 15%.
- Existing failures and findings go into the first summary. Later vulnerability reports count each new or escalated ID once across affected packages. A finding can represent a potential exposure. Configure scanning in **Updates → Package Updates → Vulnerabilities**. Notifications never initiate scans.

## Choose what matters

Notifications are off until you enable them. An existing saved plan keeps its settings. Server restarts, LMS restarts and reboot requests inherit the old host setting. Disk recovery inherits the disk setting. Other new events start off on upgrades. To adopt the suggestions, open the groups you want, choose **Use recommended**, review the selections and save.

| Group | What LMS observes | Suggested early alerts |
| --- | --- | --- |
| Server health | Reboots, LMS restarts, reboot requests, root filesystem space, sustained CPU and memory pressure | Root disk below 10% free |
| System services | Systemd failures, starts, stops and recovery, LMS restart and boot controls, blocking, removal, restoration and watchdog results | Failure or exhausted watchdog attempts |
| Updates and vulnerabilities | LMS availability and errors, package and release upgrades, APT repair, cleanup and scan results | Critical or known-exploited CVEs, failed package or OS upgrade |
| Backups and storage | Backup plans, backup and retention, restore, repository problems, resize operations and UPS transitions | Failed backup, restore or resize, or switch to battery |
| Managed hosts and sessions | Saved host checks, SSH terminal and remote desktop activity | Summary only for problems |
| Access and credentials | Sign-ins, account access, keys, credentials, local policy and trusted network changes | Summary only for failures and policy changes |
| Active Defence and firewall | Existing incidents, threat observations and firewall trials | Incidents requiring review |
| Networking and DNS | Address lists, forwarding, SSH disconnect and recovery, proxy settings and DNSCrypt actions | Summary only |
| Edge Gateway and tunnels | Routes, failed and recovered checks, denials, temporary approvals and tunnel configuration | Summary only |
| Containers and HomeLab | Docker lifecycle, exits, memory events, health transitions and saved HomeLab status | Container out of memory |
| Scheduler and runbooks | LMS task executions, definitions, maintenance schedules and saved commands | Summary only for failures and maintenance changes |
| File browser and shares | Managed file writes, transfers and deletions, shares, identities, mounts and media settings | Summary only for failures and share changes |
| SFTP server | User and key edits, server configuration, API clients and SFTP audit outcomes | Summary only |
| Messaging and Mail Relay | Email delivery settings, domains, clients and public IP monitoring | Summary only |
| AI and approvals | Approval requests, decisions, tool results, provider changes and local engine errors | Summary only for issues and configuration |
| Workspace and Portal | Publication, access, app sessions, registration, heartbeat and licence imports | Summary only |

Busy success events such as file transfers, sign-ins and container starts are normally off. For example, to track a service that repeatedly fails, keep failures on alert and starts, stops and recovery on summary. To record backup activity without sending separate success messages, keep backup success on summary and backup failure on alert.

## Monitoring limits

- LMS uses existing saved checks, application operations and audit events. It does not poll every managed server, start scans, enable Active Defence, or install monitoring tools. Turn on the underlying feature if you need its results. Remote host and route status reflect the last check made by LMS.
- CPU above 90% busy or memory below 10% available for three successive samples counts once. At least 15% idle or available clears that condition. Portal checks use an existing heartbeat from a registered, enabled connection. A gap of three minutes marks it overdue.
- Docker uses a bounded local event query when the Docker socket is present. It can catch up at most five minutes. A busy Docker daemon can discard older events. A restart can include separate stop and start events. The first healthy event is not a recovery unless LMS saw an unhealthy event first.
- A database save counts each affected rule once, even for a batch of changes. Counts from operations are collected in memory and saved on the next check. Abrupt shutdowns can lose events since the last check. Activity is a summary, not a complete audit trail. A stopped host cannot send an alert about its own outage.
- A digest shows up to 40 event types, with priority issues first. Expand the groups in **Server activity** for the full breakdown. Check **Email delivery** if the mail provider itself is unavailable.

## Clean up downloaded updates and old kernels

Open **Updates → Package Updates → Cleanup** and choose **Check for cleanup**. The check makes no changes. Review the estimates and confirm each action separately.

- **Clear downloads** clears the standard APT package cache. Installed applications remain in place. Packages may need downloading again.
- **Review removal** shows exact packages that APT considers unused. LMS protects the running kernel, a previous image of the same flavour, all newer versions and unrelated packages. Kernel removal is unavailable if the running release cannot be matched or no suitable fallback image is found. The check does not prove a fallback will boot.

LMS checks the plan again before removal. If the package list has changed, check again and review it. Cleanup is manual and never clears the journal or schedules a reboot.
