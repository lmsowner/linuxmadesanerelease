// Copyright (c) 2026 LMS Developer. All rights reserved.
// Applicable licence and release scope: see LICENSE.md for details.

// Copyright (c) 2026 LMS Developer. All rights reserved.
using System.Net;
using System.Net.NetworkInformation;
using LinuxMadeSane.Application.Contracts.Security;
using LinuxMadeSane.Application.Contracts.Updates;
using LinuxMadeSane.Core.Models.Vulnerabilities;

namespace LinuxMadeSane.Web.Services;

public enum SecurityProfile { Low, Medium, High }
public enum SecurityStep { Root, Firewall, SignIn, Keys, Isolation }
public sealed record SecurityRecommendation(string Title, string Detail, string Href, SecurityStep? Step = null,
    Guid? RuleId = null, bool Urgent = false, string? RuleAddress = null);

public sealed record SecurityNetwork(string Label, string Evidence, bool PublicAddress, bool PrivateGateway)
{
    private static readonly IPNetwork[] Local = new[] { "10.0.0.0/8", "172.16.0.0/12", "192.168.0.0/16",
        "100.64.0.0/10", "fc00::/7", "127.0.0.0/8", "::1/128" }.Select(value => IPNetwork.Parse(value)).ToArray();

    public static bool IsInternal(string value) => Within(value, Local);

    // Advice only. Peer connections and trust decisions must not inherit link-local scope.
    private static readonly IPNetwork[] LinkLocalV6 = [IPNetwork.Parse("fe80::/10")];
    internal static bool IsLinkLocalV6(string value) => Within(value, LinkLocalV6);

    private static bool Within(string value, IPNetwork[] ranges)
    {
        var parts = value.Split('/');
        if (parts.Length > 2 || !IPAddress.TryParse(parts[0], out var address)) return false;
        var bits = address.GetAddressBytes().Length * 8;
        var prefix = bits;
        if (parts.Length == 2 && (!int.TryParse(parts[1], out prefix) || prefix < 0 || prefix > bits)) return false;
        if (address.IsIPv4MappedToIPv6)
        {
            address = address.MapToIPv4();
            prefix -= 96;
        }
        return ranges.Any(n => n.BaseAddress.AddressFamily == address.AddressFamily && prefix >= n.PrefixLength && n.Contains(address));
    }

    // Only report IPv4-only when every reported binding is unambiguous.
    // A wildcard, missing inventory or extra IPv6 endpoint gets conditional advice.
    internal static bool OnlyIpv4Listeners(ICollection<string>? addresses) =>
        addresses is { Count: > 0 } && addresses.All(value =>
            Uri.TryCreate(value, UriKind.Absolute, out var uri) &&
            uri.Scheme is "http" or "https" && uri.HostNameType == UriHostNameType.IPv4);

    public static SecurityNetwork Unknown => new("Internet access unknown", "No clear default route. Check your router or cloud firewall.", false, false);

    public static SecurityNetwork Detect()
    {
        try
        {
            var adapters = NetworkInterface.GetAllNetworkInterfaces()
                .Where(n => n.OperationalStatus == OperationalStatus.Up && n.NetworkInterfaceType != NetworkInterfaceType.Loopback)
                .Select(n => n.GetIPProperties()).ToArray();
            var addresses = adapters.SelectMany(n => n.UnicastAddresses).Select(a => a.Address).ToArray();
            if (QuickSecurityCheck.HasPublicAddress(addresses)) return Assess(addresses, []);
            return Assess(addresses, adapters.SelectMany(n => n.GatewayAddresses).Select(g => g.Address));
        }
        catch (Exception ex) when (ex is NetworkInformationException or NotSupportedException or UnauthorizedAccessException)
        {
            return Unknown;
        }
    }

    public static SecurityNetwork Assess(IEnumerable<IPAddress> addresses, IEnumerable<IPAddress> gateways)
    {
        var hosts = addresses.Where(a => !IPAddress.IsLoopback(a)).ToArray();
        if (QuickSecurityCheck.HasPublicAddress(hosts))
            return new("Public address detected", "An active interface has a public IP. Inbound access depends on firewall rules.", true, false);
        var routes = gateways.Where(a => !IPAddress.IsLoopback(a) && !a.IsIPv6LinkLocal &&
            !a.Equals(IPAddress.Any) && !a.Equals(IPAddress.IPv6Any)).Distinct().ToArray();
        if (routes.Length > 0 && routes.All(a => IsInternal(a.ToString())) &&
            hosts.Any(a => IsInternal(a.ToString())))
            return new("Likely behind a router", $"Private gateway {routes[0]}. LMS cannot verify upstream filtering or port forwarding.", false, true);
        return Unknown;
    }
}

public static class SecurityProfiles
{
    public const string Updates = "/updates?nav-applicationupdates-1=packages";
    public const string Scans = Updates + "&nav-applicationupdates-2=vulnerabilities";

    public static SecurityFinding Packages(HostSystemUpdateSnapshot snapshot) =>
        new("Package updates", snapshot.LastRefreshedAtUtc == null ? CheckResult.Unknown :
            snapshot.SecurityCount > 0 ? CheckResult.Attention :
            snapshot.LastRefreshedAtUtc < DateTimeOffset.UtcNow.AddDays(-1) ? CheckResult.Unknown : CheckResult.Checked,
            snapshot.LastRefreshedAtUtc == null ? "No saved package check. Check for updates." :
            $"{snapshot.SecurityCount} security updates · {snapshot.UpgradeableCount} packages pending · checked {snapshot.LastRefreshedAtUtc:dd MMM yyyy HH:mm} UTC." +
            (snapshot.RebootRequired ? " Restart required." : "") +
            (snapshot.LastRefreshedAtUtc < DateTimeOffset.UtcNow.AddDays(-1) ? " Refresh the package list." : ""), Updates);

    public static SecurityFinding Vulnerabilities(VulnerabilityState state)
    {
        if (state.UnavailableReason is { Length: > 0 } reason) return new("Vulnerabilities", CheckResult.Unknown, reason, Scans);
        if (state.Latest == null || state.Counts is not { } counts)
            return new("Vulnerabilities", CheckResult.Unknown, "No saved vulnerability summary. Run a scan in Package Updates.", Scans);
        return new("Vulnerabilities", counts.Critical + counts.High > 0 ? CheckResult.Attention :
            state.Stale ? CheckResult.Unknown : CheckResult.Checked,
            $"{counts.Critical} critical · {counts.High} high · last scan {state.Latest.CompletedAtUtc:dd MMM yyyy HH:mm} UTC." +
            (state.Stale ? " Results may be out of date. Rescan." : ""), Scans);
    }

    public static IEnumerable<SecurityRecommendation> Plan(SecurityProfile profile, bool exposed, SshAdminOverview? ssh,
        FirewallStatusViewModel? firewall, IEnumerable<TrustedNetworkEntryViewModel> networks, IEnumerable<SecurityFinding> results,
        bool ipv4Only = false)
    {
        foreach (var f in results.Where(f => f.Result == CheckResult.Attention && f.Href is Updates or Scans or QuickSecurityCheck.Accounts))
            yield return new(f.Title, f.Detail, f.Href, Urgent: true);

        if (results.Any(f => f.Result == CheckResult.Attention && f.Href == QuickSecurityCheck.Defence))
            yield return new("Check inbound blocking", "Check Active Defence and management exemptions before turning on network blocks.", QuickSecurityCheck.Defence);

        foreach (var rule in networks.Where(r => r.IsEnabled && !r.IsAuthenticationEnabled)
            .OrderBy(r => SecurityNetwork.IsInternal(r.AddressOrCidr)))
        {
            if (SecurityNetwork.IsLinkLocalV6(rule.AddressOrCidr))
            {
                if (profile == SecurityProfile.High && !ipv4Only)
                    yield return new($"Require LMS sign-in · {rule.Label}",
                        $"High requires sign-in for devices on the same link ({rule.AddressOrCidr}).",
                        QuickSecurityCheck.Interfaces, SecurityStep.SignIn, rule.Id, RuleAddress: rule.AddressOrCidr);
                continue;
            }
            var local = SecurityNetwork.IsInternal(rule.AddressOrCidr);
            if (!local || profile == SecurityProfile.High)
                yield return new($"Require LMS sign-in · {rule.Label}", $"Protect {rule.AddressOrCidr} with LMS account sign-in.",
                    QuickSecurityCheck.Interfaces, SecurityStep.SignIn, rule.Id, !local, rule.AddressOrCidr);
        }

        if (ssh is { IsOpenSshInstalled: true, IsConfigurationValid: true, IsServiceActive: true } &&
            ssh.EffectiveSettings is { PermitRootLogin: not "unknown" } e)
        {
            if (e.PermitRootLogin != "no" || e.PermitEmptyPasswords)
                yield return new("Block direct root login and empty passwords", "Use a named administrator account and sudo. Keep the existing SSH port and user sign-in methods.",
                    QuickSecurityCheck.Ssh, SecurityStep.Root, Urgent: e.PermitEmptyPasswords || e.PermitRootLogin == "yes");
            if (profile == SecurityProfile.High && (e.PasswordAuthentication || e.KeyboardInteractiveAuthentication || !e.PublicKeyAuthentication))
                yield return new("Require SSH keys by default", "Verify your key first. Disable password and interactive login by default. Existing account-specific rules may still apply.",
                    QuickSecurityCheck.Ssh, e.PublicKeyAuthentication ? SecurityStep.Keys : null, Urgent: exposed);
            else if (exposed && e.PasswordAuthentication)
                yield return new("SSH accepts passwords", "Use High to test key-based access before disabling passwords.", QuickSecurityCheck.Ssh, Urgent: true);
        }
        else if (ssh is { IsOpenSshInstalled: true, IsConfigurationValid: false })
            yield return new("Fix the SSH configuration", "OpenSSH validation failed. Resolve errors before testing changes.", QuickSecurityCheck.Ssh, Urgent: true);

        if (firewall is { IsInstalled: true, CanManage: true } fwall &&
            (!fwall.IsActive || fwall.IncomingPolicy == "allow"))
        {
            var recommended = exposed || profile >= SecurityProfile.Medium;
            yield return new(fwall.IsActive ? "Deny unmatched inbound traffic" : "Turn on the firewall",
                recommended ? "Keep configured rules and deny other incoming connections." : "Optional on a protected LAN. Medium adds a tested host firewall.",
                QuickSecurityCheck.Firewall, recommended && string.IsNullOrWhiteSpace(fwall.Warning) ? SecurityStep.Firewall : null, Urgent: exposed);
        }
        else if (firewall is { IsInstalled: false } && (exposed || profile >= SecurityProfile.Medium))
            yield return new("Check host firewall protection", "UFW unavailable. Check your existing firewall before installing another.", QuickSecurityCheck.Firewall);
        if (firewall is { IsActive: true, RoutedPolicy: "allow" })
            yield return new("Forwarding is allowed by default", "Restrict forwarded traffic unless this server routes traffic for other devices.", QuickSecurityCheck.Firewall, Urgent: exposed);
    }
}
