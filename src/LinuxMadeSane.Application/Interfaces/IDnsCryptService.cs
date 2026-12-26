// Copyright (c) 2026 LMS Developer. All rights reserved.
// Applicable licence and release scope: see LICENSE.md for details.

using System.Net;
using System.Text.Json.Serialization;
using LinuxMadeSane.Application.Contracts.HomeLab;

namespace LinuxMadeSane.Application.Interfaces;

public interface IDnsCryptService
{
    Task<DnsCryptStatus> StatusAsync();
    // Automatic reads may only use the installed binary. Explicit loading can install it.
    Task<IReadOnlyList<DnsCryptProvider>> ReadProvidersAsync();
    Task<IReadOnlyList<DnsCryptProvider>> LoadProvidersAsync();
    Task ApplyAsync(DnsCryptSettings settings);
    Task TestAsync();
    Task StopAsync();
    Task RemoveAsync();
}

public sealed record DnsCryptStatus(bool Installed, bool Running, bool Enabled, DnsCryptSettings? Settings, bool ClientPolicyMissing = false);

public sealed record DnsCryptProvider(string Name, string Proto, bool IPv6, bool DnsSec, bool NoLog, bool NoFilter, string? Description)
{
    public bool IsRelay => Proto == "DNSCrypt relay";

    public bool Eligible(DnsCryptSettings settings) => (!IPv6 || settings.IPv6) &&
        (IsRelay || Proto == "DNSCrypt" && (!settings.DnsSec || DnsSec) &&
            (!settings.NoLog || NoLog) && (!settings.NoFilter || NoFilter) &&
            (!settings.Anonymize || Description?.Contains("incompatible with anonymization", StringComparison.OrdinalIgnoreCase) != true));
}

public sealed record DnsCryptSettings(
    int Port = 5300, bool Anonymize = false, bool DnsSec = false, bool NoLog = true,
    bool NoFilter = true, bool IPv6 = false, bool Cache = true, string[]? Resolvers = null, string[]? Relays = null,
    string[]? ListenAddresses = null, string[]? AllowedClients = null, bool MatchClientNetworks = true)
{
    public const string Local = "127.0.0.1";

    // Releases before network listening only stored the port. Never migrate those to a LAN address.
    [JsonIgnore] public string[] Addresses => ListenAddresses ?? [Local];
    [JsonIgnore] public bool NetworkEnabled => Addresses.Any(ip => ip != Local);
    [JsonIgnore] public string Endpoint => EndpointFor(Addresses.FirstOrDefault() ?? Local);
    public string EndpointFor(string ip) => new IPEndPoint(IPAddress.Parse(ip), Port).ToString();

    public void RequireLocalAddresses(IEnumerable<string> available)
    {
        var assigned = available.ToHashSet(StringComparer.Ordinal);
        if (Addresses.Any(address => address != Local && !assigned.Contains(address)))
            throw new InvalidOperationException("A selected DNS address is no longer available. Refresh and choose an active LAN or VPN interface.");
    }

    public DnsCryptSettings Validate()
    {
        if (Port != 53 && Port is < 1024 or > 65535)
            throw new InvalidOperationException("Use DNS port 53 or a port between 1024 and 65535.");
        if (!Anonymize && Relays is { Length: > 0 })
            throw new InvalidOperationException("Select anonymized DNS to use relays.");
        if (Addresses.Length is 0 or > 64)
            throw new InvalidOperationException("Choose at least one and up to 64 DNS listener addresses.");
        var addresses = Addresses.Select(address =>
        {
            if (address == Local) return Local;
            if (!IPAddress.TryParse(address, out var ip) || ip.ScopeIdIfV6() != 0 ||
                ip.IsIPv4MappedToIPv6 || !HomeLabProxySettings.IsPrivate(ip))
                throw new InvalidOperationException("Choose a specific private LAN or VPN address, or this machine only.");
            return ip.ToString();
        }).Distinct().ToArray();
        var clients = HomeLabProxySettings.Networks(AllowedClients ?? []);
        foreach (var address in addresses.Where(ip => ip != Local))
        {
            var family = IPAddress.Parse(address).AddressFamily;
            if (!clients.Any(network => IPNetwork.Parse(network).BaseAddress.AddressFamily == family))
                throw new InvalidOperationException("Allow at least one client IP or network for each selected address family.");
        }
        return this with
        {
            ListenAddresses = addresses, AllowedClients = NetworkEnabled ? clients : [],
            Resolvers = Names(Resolvers), Relays = Names(Relays)
        };
    }

    private static string[] Names(string[]? names)
    {
        if (names is not { Length: > 0 }) return [];
        if (names.Length > 16 || names.Any(n => string.IsNullOrEmpty(n) || n.Length > 128 ||
            !n.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.')))
            throw new InvalidOperationException("Choose up to 16 entries from each public list.");
        return names.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
    }

    // Explicit server_names overrides dnscrypt-proxy's automatic filters. Enforce them here too.
    public void CheckProviders(IReadOnlyList<DnsCryptProvider> providers)
    {
        var eligible = providers.Where(p => p.Eligible(this)).ToArray();
        if ((Resolvers ?? []).Any(name => !eligible.Any(p => !p.IsRelay && p.Name == name)) ||
            (Relays ?? []).Any(name => !eligible.Any(p => p.IsRelay && p.Name == name)))
            throw new InvalidOperationException("A selection is unavailable with these filters. Reload the public lists and review the selected resolvers and relays.");
    }
}
