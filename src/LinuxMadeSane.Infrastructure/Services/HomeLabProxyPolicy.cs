// Copyright (c) 2026 LMS Developer. All rights reserved.
// Applicable licence and release scope: see LICENSE.md for details.

using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using LinuxMadeSane.Application.Contracts.HomeLab;

namespace LinuxMadeSane.Infrastructure.Services;

internal sealed record ProxyWireGuardPeer(uint Mark,IPAddress Address,int Port);

internal static class HomeLabProxyPolicy
{
    internal static int UserId(HomeLabProxySettings settings) => 100000 + settings.Listeners().First().ContainerPort;

    internal static string Configuration(HomeLabProxySettings settings, string? password)
    {
        settings = settings.Validate();
        if (settings.Username.Length > 0 && (password is null || password.Length < 16 || Encoding.UTF8.GetByteCount(password) > 255))
            throw new InvalidOperationException("Set a proxy password of 16 to 255 characters.");
        var auth = settings.Username.Length == 0 ? null : new { username = settings.Username, password };
        return JsonSerializer.Serialize(new
        {
            log = new { level = "fatal" },
            admissions = new[] { new { name = "clients", whitelist = true, matchers = settings.Sources } },
            resolvers = new[] { new { name = "internet", nameservers = new[] { new { addr = "1.1.1.1:53" }, new { addr = "9.9.9.9:53" } } } },
            services = settings.Listeners().Select(p => new
            {
                name = p.Name, addr = $":{p.ContainerPort}", admission = "clients", resolver = "internet",
                handler = new { type = p.Name == "socks5" ? "socks5" : "http", auth, metadata = new { bind = false, udp = false } },
                listener = new { type = p.Name == "https" ? "tls" : "tcp",
                    tls = p.Name == "https" ? new { certFile = "/run/proxy/cert.pem", keyFile = "/run/proxy/key.pem" } : null }
            })
        }, new JsonSerializerOptions { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull });
    }

    // Install in the listener's network namespace, after Docker DNAT on ingress and
    // before Docker DNS redirection on egress. Only the proxy UID is restricted.
    internal static string Firewall(Guid id, HomeLabProxySettings settings, bool viaVpn,
        IEnumerable<IPAddress> hostAddresses, IEnumerable<IPAddress> dockerGateways, IReadOnlyList<ProxyWireGuardPeer>? peers = null)
    {
        settings = settings.Validate();
        var table = $"inet lms_proxy_{id:N}";
        var ports = string.Join(", ", settings.Listeners().Select(p => p.ContainerPort));
        var text = new StringBuilder();
        text.AppendLine($"add table {table}");
        text.AppendLine($"flush table {table}");
        text.AppendLine($"add chain {table} clients {{ type filter hook input priority -10; policy accept; }}");
        text.AppendLine($"add chain {table} destinations {{ type filter hook output priority -150; policy accept; }}");
        text.AppendLine($"add counter {table} client_rx");
        text.AppendLine($"add counter {table} client_tx");
        text.AppendLine($"add rule {table} destinations meta skuid {UserId(settings)} ct direction reply tcp sport {{ {ports} }} counter name client_tx");
        var outgoing = $"add rule {table} destinations meta skuid {UserId(settings)} ct direction original";
        var incoming = $"add rule {table} clients tcp dport {{ {ports} }}";
        foreach (var gateway in dockerGateways.Distinct())
            text.AppendLine($"{incoming} {Family(gateway)} saddr {gateway} counter drop");
        foreach (var source in settings.Sources)
            text.AppendLine($"{incoming} {Family(System.Net.IPNetwork.Parse(source).BaseAddress)} saddr {source} counter name client_rx accept");
        text.AppendLine($"{incoming} counter drop");
        // WireGuard may retain the originating socket UID on the encrypted outer UDP packet.
        // GOST cannot set SO_MARK. Match the gateway's transport mark AND its admitted peer.
        if (viaVpn)
            foreach (var peer in peers ?? [])
                text.AppendLine($"{outgoing} meta mark {peer.Mark} {Family(peer.Address)} daddr {peer.Address} udp dport {peer.Port} accept");
        if (viaVpn)
            text.AppendLine($"{outgoing} oifname != {{ \"tun0\", \"wg0\" }} counter drop");
        text.AppendLine($"{outgoing} oifname \"lo\" counter drop");
        foreach (var address in hostAddresses.Concat(dockerGateways).Where(a => !a.IsIPv6LinkLocal).Distinct())
            text.AppendLine($"{outgoing} {Family(address)} daddr {address} counter drop");
        text.AppendLine($"{outgoing} ip daddr {{ 0.0.0.0/8, 127.0.0.0/8, 169.254.0.0/16, 100.100.100.200, 168.63.129.16 }} counter drop");
        text.AppendLine($"{outgoing} ip6 daddr {{ fd00:ec2::254, fd20:ce::254 }} counter drop");
        foreach (var network in settings.InternalDestinations)
            text.AppendLine($"{outgoing} {Family(System.Net.IPNetwork.Parse(network).BaseAddress)} daddr {network} tcp dport != 0 accept");
        text.AppendLine($"{outgoing} ip daddr {{ 10.0.0.0/8, 100.64.0.0/10, 172.16.0.0/12, 192.0.0.0/24, 192.0.2.0/24, 192.88.99.0/24, 192.168.0.0/16, 198.18.0.0/15, 198.51.100.0/24, 203.0.113.0/24, 224.0.0.0/4, 240.0.0.0/4 }} counter drop");
        text.AppendLine($"{outgoing} ip6 daddr != 2000::/3 counter drop");
        text.AppendLine($"{outgoing} ip6 daddr {{ 2001::/23, 2001:db8::/32, 2002::/16 }} counter drop");
        return text.ToString();
    }

    private static string Family(IPAddress address) => address.AddressFamily == AddressFamily.InterNetwork ? "ip" : "ip6";
}
