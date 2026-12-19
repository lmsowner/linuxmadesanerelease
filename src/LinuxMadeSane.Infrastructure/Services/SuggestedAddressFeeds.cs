// Copyright (c) 2026 LMS Developer. All rights reserved.
// Applicable licence and release scope: see LICENSE.md for details.

// Copyright (c) 2026 LMS Developer. All rights reserved.
namespace LinuxMadeSane.Infrastructure.Services;

public sealed record SuggestedAddressFeed(string Alias, string Name, string Description, string Url, string Provider, string Schedule)
{
    public static IReadOnlyList<SuggestedAddressFeed> All { get; } = [
        new("ssh-attackers", "Blocklist.de · SSH", "Addresses reported for SSH attacks in the past 48 hours.", "https://lists.blocklist.de/lists/ssh.txt", "https://www.blocklist.de/en/export.html", "Hourly"),
        new("web-login-attacks", "Blocklist.de · Web logins", "Addresses reported for repeated attempts against website logins.", "https://lists.blocklist.de/lists/bruteforcelogin.txt", "https://www.blocklist.de/en/export.html", "Hourly"),
        new("ipsum-level-4", "IPsum · Level 4", "Addresses appearing on at least four lists in IPsum’s daily aggregation.", "https://raw.githubusercontent.com/stamparm/ipsum/master/levels/4.txt", "https://github.com/stamparm/ipsum", "Daily"),
        new("cins-army", "CINS Army", "Addresses flagged by the CINS intrusion detection network.", "https://cinsscore.com/list/ci-badguys.txt", "https://cinsscore.com/", "Daily"),
        new("et-compromised", "Emerging Threats · Compromised IPs", "Addresses listed as compromised by Emerging Threats.", "https://rules.emergingthreats.net/blockrules/compromised-ips.txt", "https://rules.emergingthreats.net/blockrules/", "Daily"),
        new("greensnow", "GreenSnow", "Addresses reported for network attacks, scanning and repeated login attempts.", "https://blocklist.greensnow.co/greensnow.txt", "https://greensnow.co/faq", "Hourly")
    ];
}
