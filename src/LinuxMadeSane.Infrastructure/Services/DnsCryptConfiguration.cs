// Copyright (c) 2026 LMS Developer. All rights reserved.
// Applicable licence and release scope: see LICENSE.md for details.

using System.Net;
using System.Text;
using System.Text.Json;
using LinuxMadeSane.Application.Interfaces;

namespace LinuxMadeSane.Infrastructure.Services;

internal static class DnsCryptConfiguration
{
    private const string Header = "# LMS DNSCrypt ";
    public const string State = "/var/lib/linux-made-sane-dnscrypt";

    public static DnsCryptSettings Parse(string header)
    {
        if (!header.StartsWith(Header, StringComparison.Ordinal))
            throw new InvalidOperationException("The DNSCrypt configuration is not managed by LMS.");
        return JsonSerializer.Deserialize<DnsCryptSettings>(header[Header.Length..])?.Validate()
            ?? throw new InvalidOperationException("The saved DNSCrypt settings could not be read.");
    }

    // Only constrain traffic to the managed DNS sockets. Other host firewall chains
    // can still deny a client. Keep interface names and user input out of shell code.
    public static string ClientPolicy(DnsCryptSettings input, IReadOnlyList<(string Name, string Address, string Network)> interfaces)
    {
        var settings = input.Validate();
        if (!settings.NetworkEnabled) return "";
        settings.RequireLocalAddresses(interfaces.Select(n => n.Address));
        const string table = "inet lms_dnscrypt";
        var rules = new StringBuilder();
        rules.AppendLine($"create table {table}");
        rules.AppendLine($"add chain {table} lms_dns_clients {{ type filter hook input priority -10; policy accept; }}");
        foreach (var address in settings.Addresses.Where(ip => ip != DnsCryptSettings.Local))
        {
            var device = interfaces.First(n => n.Address == address).Name;
            if (device.Length is < 1 or > 15 || device.Any(c => !(char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_')))
                throw new InvalidOperationException("Select a DNS interface with a standard Linux device name.");
            var ip = IPAddress.Parse(address);
            var family = ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork ? "ip" : "ip6";
            var match = $"add rule {table} lms_dns_clients {family} daddr {ip} meta l4proto {{ udp, tcp }} th dport {settings.Port}";
            // A lookup made on the host itself traverses lo, including the start-up probe.
            rules.AppendLine($"{match} iifname \"lo\" accept");
            foreach (var client in settings.AllowedClients!.Select(IPNetwork.Parse).Where(n => n.BaseAddress.AddressFamily == ip.AddressFamily))
                rules.AppendLine($"{match} iifname \"{device}\" {family} saddr {client} accept");
            rules.AppendLine($"{match} counter drop");
        }
        return rules.ToString();
    }

    public static string Render(DnsCryptSettings input, bool catalog = false)
    {
        var settings = input.Validate();
        var text = new StringBuilder();
        static string Flag(bool value) => value ? "true" : "false";
        static string List(string[] names) => "[" + string.Join(", ", names.Select(n => $"'{n}'")) + "]";
        text.AppendLine(Header + JsonSerializer.Serialize(settings));
        text.AppendLine($"listen_addresses = {List(settings.Addresses.Select(settings.EndpointFor).ToArray())}");
        if (settings.Resolvers is { Length: > 0 }) text.AppendLine($"server_names = {List(settings.Resolvers)}");
        text.AppendLine("ipv4_servers = true");
        text.AppendLine($"ipv6_servers = {Flag(settings.IPv6)}");
        text.AppendLine("dnscrypt_servers = true");
        text.AppendLine("doh_servers = false");
        text.AppendLine("odoh_servers = false");
        text.AppendLine($"require_dnssec = {Flag(settings.DnsSec)}");
        text.AppendLine($"require_nolog = {Flag(settings.NoLog)}");
        text.AppendLine($"require_nofilter = {Flag(settings.NoFilter)}");
        text.AppendLine($"cache = {Flag(settings.Cache)}");
        text.AppendLine("block_unqualified = true");
        text.AppendLine("block_undelegated = true");
        text.AppendLine("ignore_system_dns = true");
        text.AppendLine("netprobe_timeout = 0");
        text.AppendLine("log_level = 3");
        foreach (var source in new[] { "public-resolvers", "relays" })
        {
            text.AppendLine($"[sources.{source}]");
            text.AppendLine($"urls = ['https://raw.githubusercontent.com/DNSCrypt/dnscrypt-resolvers/master/v3/{source}.md', " +
                $"'https://download.dnscrypt.info/resolvers-list/v3/{source}.md', " +
                $"'https://cdn.jsdelivr.net/gh/DNSCrypt/dnscrypt-resolvers@master/v3/{source}.md']");
            text.AppendLine($"cache_file = '{(catalog ? "/tmp" : State)}/{source}.md'");
            text.AppendLine("minisign_key = 'U0zhu61xblqoK2a1r2tjANyXlfw0R8D1n7ab3K3QIEjwnLgO2rvlBDCh'");
            text.AppendLine("refresh_delay = 25");
        }
        if (settings.Anonymize)
        {
            var via = settings.Relays is { Length: > 0 } ? List(settings.Relays) : "['*']";
            text.AppendLine("[anonymized_dns]");
            text.AppendLine("routes = [{ server_name = '*', via = " + via + " }]");
            text.AppendLine("skip_incompatible = true");
            text.AppendLine("direct_cert_fallback = false");
        }
        return text.ToString();
    }
}
