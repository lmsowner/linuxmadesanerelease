// Copyright (c) 2026 LMS Developer. All rights reserved.
// Applicable licence and release scope: see LICENSE.md for details.

// Copyright (c) 2026 LMS Developer. All rights reserved.
using System.Net;
using System.Net.NetworkInformation;
using LinuxMadeSane.Application.Contracts.Security;
using LinuxMadeSane.Application.Services.EdgeGateway;
using LinuxMadeSane.Core.Abstractions;
using LinuxMadeSane.Infrastructure.Services;

namespace LinuxMadeSane.Web.Services;

public enum CheckResult { Attention, Unknown, Review, Checked }

public sealed record SecurityFinding(string Title, CheckResult Result, string Detail, string Href, string[]? Items = null);

public static class QuickSecurityCheck
{
    public const string Gateway = "/edge-gateway?nav-edgegateway-1=published";

    public static string RouteLists(string rules, NetworkAddressList[] lists)
    {
        var names = EdgeGatewayRouteValidator.SplitList(rules).Where(NetworkAliasName.Reference)
            .Where(r => r.StartsWith('!')).Select(r => r[2..]).Distinct().ToArray();
        if (names.Length == 0) return "No route blocklist";
        return string.Join(", ", names.Select(name => lists.Any(l => l.Name == name && l.Members.Any())
            ? $"Blocklist {name}" : $"Missing or empty blocklist {name}"));
    }

    public const string Firewall = "/security?nav-settings-1=firewall";
    public const string Defence = "/security?nav-settings-1=active-defence";
    public const string Ssh = "/security?nav-settings-1=ssh-admin";
    public const string Interfaces = "/network/trusted-networks";
    public const string Accounts = "/shares/identities?nav-shareidentities-1=remote-access-users";

    public static SecurityFinding Access(IEnumerable<TrustedNetworkEntryViewModel> entries, string session = "", bool trial = false)
    {
        var enabled = entries.Where(e => e.IsEnabled).ToArray();
        var direct = enabled.Where(e => !e.IsAuthenticationEnabled).Select(e => e.AddressOrCidr).ToArray();
        var external = direct.Any(value => !SecurityNetwork.IsInternal(value) && !SecurityNetwork.IsLinkLocalV6(value));
        return new("LMS sign-in", external ? CheckResult.Attention : direct.Length > 0 ? CheckResult.Review :
            enabled.Length == 0 || trial ? CheckResult.Review : CheckResult.Checked,
            (session.Length > 0 ? $"Current session · {session}. " : "") + (trial ? "Temporary access trial active. " : "") +
            (direct.Length > 0 ? $"{direct.Length} rules allow trust. Check that only intended LAN clients can manage LMS without signing in." :
            enabled.Length == 0 ? "No enabled access rules found. Check recovery access." :
            $"All {enabled.Length} enabled access rules require sign-in."), Interfaces, direct);
    }

    public static SecurityFinding Credentials(IEnumerable<SecurityUserViewModel> users, HashSet<Guid> keys)
    {
        var enabled = users.Where(u => u.IsEnabled).ToArray();
        var missing = enabled.Count(u => !u.HasOtpSecret && !keys.Contains(u.Id));
        return new("Passkeys and authenticator codes", enabled.Length == 0 || missing > 0 ? CheckResult.Attention : CheckResult.Checked,
            enabled.Length == 0 ? "No enabled LMS accounts. Set up an administrator before restricting access." :
            $"{enabled.Length} enabled accounts · {enabled.Count(u => keys.Contains(u.Id))} with passkeys · {enabled.Count(u => u.HasOtpSecret)} with OTP · {missing} with neither. Enrolment alone does not prove MFA is required.", Accounts);
    }

    // Keep local socket inventory available even on hosts without UFW.
    public static SecurityFinding Listeners()
    {
        var ip = IPGlobalProperties.GetIPGlobalProperties();
        var ports = ip.GetActiveTcpListeners().Select(e => (Protocol: "TCP", Endpoint: e))
            .Concat(ip.GetActiveUdpListeners().Select(e => (Protocol: "UDP", Endpoint: e)))
            .Where(p => !IPAddress.IsLoopback(p.Endpoint.Address))
            .Distinct().OrderBy(p => p.Endpoint.Port)
            .Select(p => $"{p.Protocol} {p.Endpoint}").ToArray();
        return new("Listening ports", ports.Length > 0 ? CheckResult.Review : CheckResult.Checked,
            $"{ports.Length} non-loopback TCP/UDP bindings. Confirm each service is intended.", Firewall, ports);
    }

    public static bool IsPublicFacing(bool? publicAddress, bool forwardedFromInternet) =>
        publicAddress == true || forwardedFromInternet;

    public static bool HasPublicAddress(IEnumerable<IPAddress> addresses) =>
        addresses.Any(ip => NetworkThreatFeed.PublicHost((ip.IsIPv4MappedToIPv6 ? ip.MapToIPv4() : ip).ToString()));

    public static bool? DetectPublicAddress()
    {
        try
        {
            return HasPublicAddress(NetworkInterface.GetAllNetworkInterfaces()
                .Where(n => n.OperationalStatus == OperationalStatus.Up && n.NetworkInterfaceType != NetworkInterfaceType.Loopback)
                .SelectMany(n => n.GetIPProperties().UnicastAddresses).Select(a => a.Address));
        }
        catch (Exception e) when (e is NetworkInformationException or PlatformNotSupportedException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    public static SecurityFinding[] Perimeter(FirewallStatusViewModel f, bool publicFacing)
    {
        var advisory = publicFacing ? CheckResult.Attention : CheckResult.Review;
        var reliable = f.IsInstalled && f.CanManage && string.IsNullOrWhiteSpace(f.Warning);
        var restrictive = f.IncomingPolicy.ToLowerInvariant() is "deny" or "reject";
        var allows = f.Rules.Where(r => r.IsEnabled && !r.Action.EndsWith(" OUT", StringComparison.OrdinalIgnoreCase) && (r.Action.StartsWith("ALLOW", StringComparison.OrdinalIgnoreCase)
            || r.Action.StartsWith("LIMIT", StringComparison.OrdinalIgnoreCase)))
            .Select(r => $"{r.Action} {r.Destination} from {r.Source}").ToArray();
        return [
            new("Firewall", !f.IsInstalled || !f.CanManage ? CheckResult.Unknown : !f.IsActive ? advisory :
                !reliable || f.IncomingPolicy == "unknown" ? CheckResult.Unknown :
                !restrictive || f.RoutedPolicy == "allow" ? advisory : f.ActiveTrial != null ? CheckResult.Review : CheckResult.Checked,
                !f.IsInstalled || !f.CanManage ? "Cannot verify UFW. Check installation, permissions and any alternative firewall." :
                !f.IsActive ? (publicFacing
                    ? "UFW is inactive on a public-facing host. Verify equivalent filtering or enable a firewall after confirming recovery access."
                    : "UFW is inactive. Review whether your network already provides the filtering you need.") :
                $"UFW active · incoming {f.IncomingPolicy} · routed {f.RoutedPolicy}." +
                (!reliable ? " Some data could not be read." : "") + (f.ActiveTrial != null ? " Temporary trial active." : ""), Firewall),
            new("Inbound rules", !reliable ? CheckResult.Unknown : !f.IsActive || allows.Length > 0 ? CheckResult.Review : CheckResult.Checked,
                reliable && f.IsActive ? $"{allows.Length} allow or limit rules. Review broad sources, including IPv6." : reliable ? "UFW is off. Saved allowances are inactive." : "Live allowances could not be confirmed.", Firewall, allows)
        ];
    }

    public static SecurityFinding OpenSsh(SshAdminOverview s)
    {
        var e = s.EffectiveSettings;
        if (!s.IsOpenSshInstalled || !s.IsConfigurationValid || e.PermitRootLogin == "unknown")
            return new("SSH Server", s.IsOpenSshInstalled && !s.IsConfigurationValid ? CheckResult.Attention : CheckResult.Unknown,
                !s.IsOpenSshInstalled ? "OpenSSH installation not detected." : "Could not validate effective SSH settings.", Ssh);
        var risks = new List<string>();
        if (e.PermitRootLogin != "no") risks.Add(e.PermitRootLogin switch
        {
            "without-password" or "prohibit-password" => "Root can sign in with a key",
            "yes" => "Direct root login allowed",
            _ => $"Root login policy is {e.PermitRootLogin}"
        });
        if (e.PermitEmptyPasswords) risks.Add("Empty passwords permitted");
        if (e.PasswordAuthentication) risks.Add("Password authentication enabled");
        if (!e.PublicKeyAuthentication) risks.Add("Public key authentication disabled");
        var review = e.KeyboardInteractiveAuthentication || s.ActiveTrial != null || !s.IsServiceActive;
        return new("SSH Server", risks.Count > 0 ? CheckResult.Attention : review ? CheckResult.Review : CheckResult.Checked,
            (s.IsServiceActive ? "Service active. " : "Service inactive. Check socket activation. ") +
            (risks.Count == 0 ? "Keys enabled, root login and password login disabled. " : string.Join(". ", risks) + ". ") +
            (e.KeyboardInteractiveAuthentication ? $"Verify keyboard-interactive requirements ({e.AuthenticationMethods}). " : "") +
            (s.ActiveTrial != null ? "Temporary trial active. " : "") + "Review per-user exceptions.", Ssh);
    }

    public static SecurityFinding Blocking(bool forwarded, NetworkThreatPolicy policy, NetworkAddressList[] lists,
        int indicators, bool recentObservation, bool publicFacing)
    {
        string Direction(NetworkAddressList list) => forwarded ? list.Forwarded : list.Inbound;
        var mode = forwarded ? policy.Forwarded : policy.Inbound;
        var blocks = lists.Count(l => Direction(l) == "Block" && l.Members.Any());
        var exemptions = lists.Count(l => Direction(l) == "Allow" && l.Members.Any()) + policy.Exceptions.Count(e => e.Until == null || e.Until > DateTimeOffset.UtcNow);
        var configured = policy.Attach && (blocks > 0 || mode == "Block" && indicators > 0);
        return new(forwarded ? "Routed traffic" : "Direct access and local relays",
            !configured ? (publicFacing && !forwarded ? CheckResult.Attention : CheckResult.Review) : !recentObservation ? CheckResult.Unknown : CheckResult.Review,
            (policy.Attach ? "" : "Firewall hooks disabled. ") +
            $"{(forwarded ? "Forwarded" : "Inbound")} feed policy {mode} · {indicators} block-eligible indicators · {blocks} populated blocklists · {exemptions} exception rules or lists. " +
            (!configured ? (forwarded ? "If routing traffic, review blocking." : "No inbound blocking configured.") : !recentObservation ? "No recent healthy observation." :
            "Blocking configured. Verify enforcement and management exemptions."), Defence);
    }
}
