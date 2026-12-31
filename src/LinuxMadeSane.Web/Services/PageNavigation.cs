// Copyright (c) 2026 LMS Developer. All rights reserved.
// Applicable licence and release scope: see LICENSE.md for details.
namespace LinuxMadeSane.Web.Services;

public sealed record PageNavigationItem(string Label, string Href, IReadOnlyList<PageNavigationItem>? Children = null);

// Navigation only: destinations select existing rendered tabs, never run actions.
public static class PageNavigation
{
    public static IReadOnlyList<PageNavigationItem> Pages { get; } =
    [
        new("Overview", "/", [
            new("Overview", "/?nav-systemanalysis-1=overview"),
            new("Performance", "/?nav-systemanalysis-1=performance"),
            new("Network", "/?nav-systemanalysis-1=network"),
            new("Configuration", "/?nav-systemanalysis-1=configuration"),
            new("Disk I/O", "/?nav-systemanalysis-1=disk"),
            new("Drive Usage", "/?nav-systemanalysis-1=drive-usage"),
            new("Process Details", "/?nav-systemanalysis-1=processes")
        ]),
        new("Hosts", "/hosts", [
            new("LMS Hosts", "/hosts?nav-hosts-1=lms"),
            new("SSH Hosts", "/hosts?nav-hosts-1=ssh"),
            new("SFTP Hosts", "/hosts?nav-hosts-1=sftp"),
            new("Remote Desktop (RDP/VNC)", "/hosts?nav-hosts-1=remote-desktop")
        ]),
        new("Backup & Storage", "/storage", [
            new("Overview", "/storage?nav-storage-1=overview"),
            new("Backup & Restore", "/storage?nav-storage-1=backup"),
            new("Disk health", "/storage?nav-storage-1=health"),
            new("History", "/storage?nav-storage-1=history")
        ]),
        new("Networking", "/network", [
            new("Devices", "/network/devices"),
            new("Exposure", "/network/exposure"),
            new("Network Interfaces", "/network/trusted-networks"),
            new("Port Forwarding", "/network/port-forwarding"),
            new("SSH Forwards", "/network/ssh-forwards"),
            new("Proxy Servers", "/network/proxy-servers"),
            new("DNSCrypt", "/network/dnscrypt"),
            new("LMS Connect", "/network/direct-connect"),
            new("Messaging", "/network/messaging")
        ]),
        new("System", "/system", [
            new("Services", "/system/services", [new("Active services", "/system/services?nav-services-1=active"), new("Removed services", "/system/services?nav-services-1=removed")]),
            new("Search logs", "/system/logs", [
                new("All logs", "/system/logs?nav-logs-1=all"),
                new("Journal", "/system/logs?nav-logs-1=journal"),
                new("Choose files", "/system/logs?nav-logs-1=file"),
                new("Files only", "/system/logs?nav-logs-1=files"),
                new("Custom path", "/system/logs?nav-logs-1=custom")
            ]),
            new("AI Services", "/system/ai", [
                new("Providers", "/system/ai?nav-aioverview-1=providers"),
                new("Local AI", "/system/ai?nav-aioverview-1=engine")
            ]),
            new("Scheduling", "/system/scheduling"),
            new("Runbooks", "/system/runbooks"),
            new("Power / UPS", "/system/ups"),
            new("Time", "/system/time")
        ]),
        new("Edge Gateway", "/edge-gateway", [
            new("On-Demand Apps", "/edge-gateway?tab=on-demand-apps"),
            new("Services", "/edge-gateway?nav-edgegateway-1=published"),
            new("Workspace", "/edge-gateway?nav-edgegateway-1=workspace"),
            new("Access", "/edge-gateway?nav-edgegateway-1=access"),
            new("Mail Relay", "/edge-gateway?nav-edgegateway-1=mail-relay", [
                new("LMS / Edge Gateway", "/edge-gateway?nav-edgegateway-1=mail-relay&nav-mailrelayprovidersetup-1=0"),
                new("Microsoft 365", "/edge-gateway?nav-edgegateway-1=mail-relay&nav-mailrelayprovidersetup-1=5"),
                new("Gmail", "/edge-gateway?nav-edgegateway-1=mail-relay&nav-mailrelayprovidersetup-1=6"),
                new("Amazon SES", "/edge-gateway?nav-edgegateway-1=mail-relay&nav-mailrelayprovidersetup-1=7")
            ]),
            new("Setup", "/edge-gateway?nav-edgegateway-1=setup"),
            new("Diagnostics", "/edge-gateway?nav-edgegateway-1=diagnostics"),
            new("Caddy", "/edge-gateway?nav-edgegateway-1=caddy")
        ]),
        new("Virtualisation", "/virtualisation", [
            new("Virtual Machines", "/virtualisation"),
            new("Networks", "/virtualisation/networks"),
            new("Disks", "/virtualisation/disks"),
            new("Images & ISOs", "/virtualisation/images"),
            new("Settings", "/virtualisation/settings"),
            new("Docker containers", "/home-lab/apps?tab=containers"),
            new("Home Lab", "/home-lab/apps?tab=apps", [
                new("Managed containers", "/home-lab/apps?tab=apps"),
                new("Storage", "/home-lab/apps?tab=storage"),
                new("Recipes", "/home-lab/apps?tab=prompts")
            ])
        ]),
        new("Updates", "/updates", [
            new("Server Updates", "/updates?nav-applicationupdates-1=server"),
            new("Package Updates", "/updates?nav-applicationupdates-1=packages", [
                new("Packages", "/updates?nav-applicationupdates-1=packages&nav-applicationupdates-2=packages"),
                new("Vulnerabilities", "/updates?nav-applicationupdates-1=packages&nav-applicationupdates-2=vulnerabilities")
            ]),
            new("Server Upgrades", "/updates?nav-applicationupdates-1=upgrades"),
            new("Schedule", "/updates?nav-applicationupdates-1=schedule")
        ]),
        new("Desktop Assistant", "/desktop-assistant", [
            new("Assistant", "/desktop-assistant?nav-rdpoptimizeroverview-1=assistant"),
            new("Desktop Setup", "/desktop-assistant?nav-rdpoptimizeroverview-1=setup")
        ]),
        new("Security", "/security", [
            new("Quick check", "/security?nav-settings-1=quick-check"),
            new("Firewall", "/security?nav-settings-1=firewall"),
            new("Active Defence", "/security?nav-settings-1=active-defence"),
            new("Address lists", "/security?nav-settings-1=address-lists"),
            new("SSH Server", "/security?nav-settings-1=ssh-admin"),
            new("Post-quantum protection", "/security?nav-settings-1=post-quantum")
        ]),
        new("User Credentials", "/shares/identities", [
            new("Linux Host Users", "/shares/identities?nav-shareidentities-1=users"),
            new("Linux Host Groups", "/shares/identities?nav-shareidentities-1=groups"),
            new("All Linux Host Users", "/shares/identities?nav-shareidentities-1=local-users"),
            new("LMS Accounts", "/shares/identities?nav-shareidentities-1=remote-access-users"),
            new("Saved Credentials", "/shares/identities?nav-shareidentities-1=credentials")
        ]),
        new("File Sharing", "/shares", [
            new("Network mounts", "/shares?nav-sharemounts-1=network-mounts"),
            new("SSH Mount", "/shares?nav-sharemounts-1=ssh-mounts"),
            new("Network shares", "/shares?nav-sharemounts-1=network-shares"),
            new("SFTP Server", "/shares?nav-sharemounts-1=sftp-server", [
                new("Overview", "/shares?nav-sharemounts-1=sftp-server&nav-sftpservermanager-1=overview"),
                new("Setup", "/shares?nav-sharemounts-1=sftp-server&nav-sftpservermanager-1=setup"),
                new("Users", "/shares?nav-sharemounts-1=sftp-server&nav-sftpservermanager-1=users"),
                new("User Details", "/shares?nav-sharemounts-1=sftp-server&nav-sftpservermanager-1=details"),
                new("Audit / History", "/shares?nav-sharemounts-1=sftp-server&nav-sftpservermanager-1=audit"),
                new("API and documentation", "/shares?nav-sharemounts-1=sftp-server&nav-sftpservermanager-1=api", [new("curl", "/shares?nav-sharemounts-1=sftp-server&nav-sftpservermanager-1=api&nav-sftplanguagetabs-1=curl"), new("Python", "/shares?nav-sharemounts-1=sftp-server&nav-sftpservermanager-1=api&nav-sftplanguagetabs-1=Python"), new("C#", "/shares?nav-sharemounts-1=sftp-server&nav-sftpservermanager-1=api&nav-sftplanguagetabs-1=C%23"), new("Java", "/shares?nav-sharemounts-1=sftp-server&nav-sftpservermanager-1=api&nav-sftplanguagetabs-1=Java")])
            ])
        ]),
        new("About", "/about", [
            new("About", "/about"),
            new("Licensing", "/about?tab=licensing", [
                new("This instance", "/about?tab=licensing&document=instance"),
                new("LMS licence", "/about?tab=licensing&document=LICENSE"),
                new("Usage policy", "/about?tab=licensing&document=LICENSING.md"),
                new("Commercial terms", "/about?tab=licensing&document=COMMERCIAL-LICENSE.md"),
                new("Copyright", "/about?tab=licensing&document=NOTICE"),
                new("Trademarks", "/about?tab=licensing&document=TRADEMARKS.md")
            ]),
            new("Packages & acknowledgements", "/about?tab=packages", [
                new("Packages", "/about?tab=packages&nav-about-3=inventory"),
                new("Third-party notices", "/about?tab=packages&nav-about-3=third-party"),
                new("System tools", "/about?tab=packages&nav-about-3=tools")
            ])
        ])
    ];
}
