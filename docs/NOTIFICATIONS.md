# Server email and update cleanup

## Set up a quiet inbox

1. Open **Networking → Messaging → Email delivery**. Enable a provider, save it and send a test. A successful test verifies the sender. Editing the provider pauses notifications until the next successful test.
2. In **Notifications**, enter one address or a distribution list. Choose a daily, weekly (Monday) or monthly (first day) summary and a time in the server's time zone. The default is daily at 08:00.
3. Choose **Summary** for routine activity and **Alert + summary** for changes that need prompt attention. Choose **Off** to stop recording a category. The default priority category covers critical or known-exploited CVEs. You can also put high severity findings and service failures on alert.
4. Use **Preview email** to see the selected activity period. Empty periods use labelled examples. The preview never sends email. It uses the host's current login brand, including any Portal-managed organisation name and accent. A personal browser palette only affects that browser.
5. Turn on **Enabled** and save. Disabling notifications or changing the recipient clears pending mail and local notification history.

LMS groups alerts by server on a one-minute check. It attempts at most one alert per hour and defaults to two per rolling 24 hours. Set the limit from one to six. Identical events are suppressed for 24 hours. The next summary includes repeats and events over the limit, including counts of events already alerted. Empty summaries are skipped. Missed periods produce one catch-up summary. Delivery failures retain pending activity and delay attempts for at least one hour. Sign-in mail and any separate service watchdog emails keep their own rules.

**Server activity** shows the current day or the last 7 or 30 calendar days. The local history keeps up to 31 daily totals with up to five examples per category. An email can contain the hostname, service names and CVE identifiers. Choose recipients accordingly.

- Service monitoring compares systemd snapshots. It observes running services, stops, failed units and recoveries. Changes entirely between checks may be missed.
- Host activity includes reboots, LMS restarts, requests to reboot Linux and low root disk space. Disk warnings start below 10% free and clear at 15%.
- Existing failures and findings go into the first summary. Later vulnerability reports count each new or escalated ID once across affected packages. A finding can represent a potential exposure. Configure scanning in **Updates → Package Updates → Vulnerabilities**. Notifications never initiate scans.

## Clean up downloaded updates and old kernels

Open **Updates → Package Updates → Cleanup** and choose **Check for cleanup**. The check makes no changes. Review the estimates and confirm each action separately.

- **Clear downloads** clears the standard APT package cache. Installed applications remain in place. Packages may need downloading again.
- **Review removal** shows exact packages that APT considers unused. LMS protects the running kernel, a previous image of the same flavour, all newer versions and unrelated packages. Kernel removal is unavailable if the running release cannot be matched or no suitable fallback image is found. The check does not prove a fallback will boot.

LMS checks the plan again before removal. If the package list has changed, check again and review it. Cleanup is manual and never clears the journal or schedules a reboot.
