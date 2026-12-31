// Copyright (c) 2026 LMS Developer. See LICENSE.md.
using System.Net;
using LinuxMadeSane.Core.Abstractions;
using LinuxMadeSane.Core.Models.Caddy;
using LinuxMadeSane.Core.Models.RdpOptimizer;
using LinuxMadeSane.Web.Components.Ui;

namespace LinuxMadeSane.Web.Services;

public sealed record CaddySocket(string Protocol, string Address, int Port)
{
    public string Endpoint => $"{CaddyBindAddressFormatter.FormatHostForEndpointLabel(Address)}:{Port}";
}

public sealed record CaddyListeners(IReadOnlyList<UiNetworkInterfaceIpOption> Interfaces,
    IReadOnlyList<CaddySocket>? Sockets, DateTimeOffset Checked)
{
    public static async Task<CaddyListeners> ReadAsync(ILinuxCommandRunner runner, bool allowed)
    {
        var interfaces = UiNetworkInterfaceIpCatalog.GetOptions(false, false, true).ToList();
        if (System.Net.Sockets.Socket.OSSupportsIPv6)
            interfaces.Add(new("::1", "Loopback", "IPv6", UiNetworkInterfaceIpScope.Loopback));
        if (allowed)
        {
            try
            {
                var result = await runner.RunAsync(new LinuxCommandRequest("ss", ["-H", "-lntup"], true,
                    TimeSpan.FromSeconds(4), "Identify local listening services") { IsOptionalExternalTool = true }, false, default);
                if (result.ExitCode == 0 && result.StandardOutput.Contains("users:(", StringComparison.Ordinal))
                    return new(interfaces, Parse(result.StandardOutput), DateTimeOffset.UtcNow);
            }
            catch (Exception) { /* Keep the route editor available without socket ownership data. */ }
        }
        return new(interfaces, null, DateTimeOffset.UtcNow);
    }

    public static CaddySocket[] Parse(string output)
    {
        var sockets = new HashSet<CaddySocket>();
        foreach (var line in output.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var parts = line.Split((char[]?)null, 7, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length != 7 || !parts[6].Contains("(\"caddy\",pid=", StringComparison.Ordinal) ||
                parts[0] is not ("tcp" or "udp") || parts[0] == "tcp" && parts[1] != "LISTEN") continue;
            var split = parts[4].LastIndexOf(':');
            if (split <= 0 || !int.TryParse(parts[4][(split+1)..], out var port) || port is < 1 or > 65535) continue;
            var address = parts[4][..split].Trim('[',']');
            if (address != "*" && !IPAddress.TryParse(address, out _)) continue;
            sockets.Add(new(parts[0].ToUpperInvariant(), address, port));
        }
        return sockets.OrderBy(s => s.Port).ThenBy(s => s.Address).ToArray();
    }

    public static bool Any(string address) => address is "*" or "0.0.0.0" or "::";
    public string Network(string address)
    {
        if (Any(address)) return address == "*" ? "All interfaces" : address == "::" ? "All IPv6 interfaces" : "All IPv4 interfaces";
        if (IPAddress.TryParse(address, out var ip) && IPAddress.IsLoopback(ip)) return "This server only";
        var option = Interfaces.FirstOrDefault(i => i.Address == address);
        if (option == null) return "Interface unavailable";
        return option.InterfaceName.StartsWith("tailscale", StringComparison.OrdinalIgnoreCase)
            ? $"Tailscale · {option.InterfaceName}" : option.InterfaceName;
    }

    public string Status(string address, int port)
    {
        if (Sockets == null) return "Status unknown";
        var live = Sockets.Where(s => s.Protocol == "TCP" && s.Port == port);
        if (live.Any(s => s.Address == address || Any(address) && s.Address == "*")) return "Listening";
        if (live.Any(s => Any(s.Address))) return "Check wider binding";
        return "No matching listener";
    }

    public string Guidance(string address)
    {
        if (Any(address)) return "All interfaces includes public, VPN and future addresses. Choose individual addresses to limit access.";
        if (IPAddress.TryParse(address, out var ip) && IPAddress.IsLoopback(ip)) return "Only software on this server can connect directly.";
        var option = Interfaces.FirstOrDefault(i => i.Address == address);
        if (option == null) return "This address is missing. Caddy may fail to start or reload.";
        if (option.InterfaceName.StartsWith("tailscale", StringComparison.OrdinalIgnoreCase))
            return "Devices allowed by Tailscale can connect. If this address is missing at startup, all Caddy routes may be unavailable.";
        return option.Scope switch
        {
            UiNetworkInterfaceIpScope.PrivateLan => "Devices with a route to this private network may connect, including routed VPN clients.",
            UiNetworkInterfaceIpScope.Public or UiNetworkInterfaceIpScope.Ipv6 => "Devices on the internet may be able to connect if routing and firewall rules allow it.",
            _ => "Devices that can reach this address may connect. Check network and firewall rules."
        };
    }

    public static string Toggle(string value, string address)
    {
        var selected = string.IsNullOrWhiteSpace(value) ? new List<string>() : CaddyBindAddressFormatter.NormalizeMany(value).ToList();
        if (Any(address)) return "0.0.0.0";
        selected.RemoveAll(Any);
        if (!selected.Remove(address)) selected.Add(address);
        return string.Join(", ", selected);
    }
}
