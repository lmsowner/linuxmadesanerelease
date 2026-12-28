// Copyright (c) 2026 LMS Developer. All rights reserved.
// Applicable licence and release scope: see LICENSE.md for details.

using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text.Json;
using LinuxMadeSane.Core.Models.HomeLab;

namespace LinuxMadeSane.Application.Contracts.HomeLab;

public sealed record HomeLabProxySettings(
    string Address, int HttpPort, int SocksPort, string[] Sources, string[] InternalDestinations,
    string Username = "", string CertificateHost = "", bool PublicAccess = false, bool RequestCertificate = false,
    string[]? AdditionalAddresses = null, bool? MatchClientNetworks = null)
{
    public const string AllIPv4 = "0.0.0.0";
    public const string AppId = "proxy-server";
    public const string ConfigurationKey = "lms-proxy-settings";
    public const string ImageTag = "3.3.3@sha256:f266f957c6e4f8d433ed23202a5745fa4969d08f3f0ef034fb9357345e16ad67";
    public const string Image = "gogost/gost:" + ImageTag;
    public IEnumerable<HomeLabPortManifest> Listeners()
    {
        if (HttpPort > 0) yield return new(CertificateHost.Length > 0 ? "https" : "http", HttpPort, Primary: true, HostBindingAddress: Address);
        if (SocksPort > 0) yield return new("socks5", SocksPort, Primary: HttpPort == 0, HostBindingAddress: Address);
    }

    // Keep Address as the first binding so existing single-interface installations load unchanged.
    public IEnumerable<string> BindAddresses() => new[] { Address }.Concat(AdditionalAddresses ?? []);

    public IEnumerable<HomeLabPortManifest> PublishedListeners() =>
        Listeners().SelectMany(listener => BindAddresses().Select(ip => listener with { HostBindingAddress = ip }));

    public IEnumerable<string> ClientAddresses() => Address == AllIPv4
        ? Interfaces(PublicAccess).Select(n => n.Address).Where(IsIPv4).Distinct()
        : BindAddresses();

    public void ValidateHostBindings() => ValidateHostBindings(Interfaces(true).Select(n => n.Address));

    public void ValidateHostBindings(IEnumerable<string> hostAddresses)
    {
        var available = hostAddresses.ToHashSet();
        if (Address == AllIPv4)
        {
            if (!available.Any(IsIPv4)) throw new InvalidOperationException("No IPv4 interface is available.");
            if (!PublicAccess && available.Where(IsIPv4).Any(ip => !IsPrivate(IPAddress.Parse(ip))))
                throw new InvalidOperationException("This host has a public IPv4 address. Select specific private interfaces or enable public HTTPS access in Advanced.");
        }
        else if (BindAddresses().Any(ip => !available.Contains(ip)))
            throw new InvalidOperationException("One or more selected addresses are unavailable. Choose interfaces on this host.");
    }

    private static bool IsIPv4(string value) => IPAddress.Parse(value).AddressFamily == AddressFamily.InterNetwork;
    internal static bool IsPrivate(IPAddress address) => PrivateNetworks.Any(n => n.Contains(address));

    // Docker publishes TCP sockets. HTTP, HTTPS and SOCKS5 are selected inside the proxy.
    public bool HasSameGatewayBindings(HomeLabProxySettings other) =>
        PublishedListeners().Select(p => (p.HostBindingAddress, p.ContainerPort)).ToHashSet()
            .SetEquals(other.PublishedListeners().Select(p => (p.HostBindingAddress, p.ContainerPort)));

    public bool HasSameConfiguration(HomeLabProxySettings other) =>
        (this with { Address = other.Address, AdditionalAddresses = other.AdditionalAddresses, MatchClientNetworks = other.MatchClientNetworks,
            Sources = other.Sources, InternalDestinations = other.InternalDestinations }) == other &&
        BindAddresses().ToHashSet().SetEquals(other.BindAddresses()) &&
        Sources.ToHashSet().SetEquals(other.Sources) &&
        InternalDestinations.ToHashSet().SetEquals(other.InternalDestinations);

    public static HomeLabProxySettings Read(IReadOnlyDictionary<string,string> values)
    {
        if (!values.TryGetValue(ConfigurationKey, out var json) || json.Length > 8192)
            throw new InvalidOperationException("Choose the listener and allowed networks in Proxy Servers.");
        return (JsonSerializer.Deserialize<HomeLabProxySettings>(json) ?? throw new InvalidOperationException("Proxy settings are missing.")).Validate();
    }

    public HomeLabProxySettings Validate()
    {
        if (AdditionalAddresses is { Length: >= 64 })
            throw new InvalidOperationException("Select up to 64 listener addresses.");
        var addresses = BindAddresses().Select(value =>
        {
            if (!IPAddress.TryParse(value, out var ip) || ip.ScopeIdIfV6() != 0 ||
                !(value == AllIPv4 || IsPrivate(ip) || PublicAccess && PublicAddress(ip)))
                throw new InvalidOperationException("Select a LAN or VPN interface address.");
            return ip.ToString();
        }).Distinct().ToArray();
        if (addresses.Length > 1 && addresses.Contains(AllIPv4))
            throw new InvalidOperationException("Choose all IPv4 interfaces or individual addresses.");
        if ((HttpPort == 0 && SocksPort == 0) || HttpPort == SocksPort ||
            new[] { HttpPort, SocksPort }.Any(p => p != 0 && p is < 1024 or > 65535))
            throw new InvalidOperationException("Choose distinct listener ports between 1024 and 65535.");
        if (Username is null || System.Text.Encoding.UTF8.GetByteCount(Username) > 255 || Username.Contains(':') || Username.Any(char.IsControl))
            throw new InvalidOperationException("Enter a valid proxy username.");
        if (CertificateHost is null || CertificateHost.Length > 253 || CertificateHost.Length > 0 &&
            (HttpPort == 0 || Uri.CheckHostName(CertificateHost) != UriHostNameType.Dns || CertificateHost.Any(c => !(char.IsAsciiLetterOrDigit(c) || c is '-' or '.'))))
            throw new InvalidOperationException("Select the DNS hostname of the HTTPS proxy certificate.");
        if (RequestCertificate && CertificateHost.Length == 0) throw new InvalidOperationException("Enter the hostname for the requested certificate.");
        if (PublicAccess && (Username.Length == 0 || CertificateHost.Length == 0 || SocksPort != 0))
            throw new InvalidOperationException("Public access requires an HTTPS proxy certificate, authentication and HTTP as the only listener.");
        var sources = Networks(Sources, PublicAccess);
        if (sources.Length == 0) throw new InvalidOperationException("Select at least one allowed source address or network.");
        return this with
        {
            Address = addresses[0], AdditionalAddresses = addresses.Length > 1 ? addresses[1..] : null,
            Sources = sources, InternalDestinations = Networks(InternalDestinations)
        };
    }

    private static readonly System.Net.IPNetwork[] PrivateNetworks =
        new[] { "10.0.0.0/8", "172.16.0.0/12", "192.168.0.0/16", "100.64.0.0/10", "fc00::/7" }.Select(System.Net.IPNetwork.Parse).ToArray();

    // Tailscale gives each host a /32 or /128. Suggest peer addresses only on
    // the Tailscale device, never on a carrier network with the same range.
    public static string? ClientNetwork((string Name, string Address, string Network) item)
    {
        if (!IPAddress.TryParse(item.Address, out var ip) || !IsPrivate(ip)) return null;
        if (item.Name.StartsWith("tailscale", StringComparison.OrdinalIgnoreCase))
        {
            foreach (var range in new[] { "100.64.0.0/10", "fd7a:115c:a1e0::/48" })
                if (IPNetwork.Parse(range).Contains(ip)) return range;
        }
        return IPNetwork.TryParse(item.Network, out var network) && network.Contains(ip) &&
            PrivateNetworks.Any(n => n.Contains(network.BaseAddress) && network.PrefixLength >= n.PrefixLength)
            ? network.ToString() : null;
    }

    public static string[] SuggestedSources(IEnumerable<(string Name, string Address, string Network)> interfaces,
        IEnumerable<string> selected) => interfaces.Where(n => selected.Contains(n.Address))
            .Select(ClientNetwork).OfType<string>().Distinct().ToArray();

    internal static string[] Networks(string[]? values, bool allowPublic = false)
    {
        if (values is null || values.Length > 64) throw new InvalidOperationException("Use up to 64 source or destination networks.");
        return values.Select(value =>
        {
            if (string.IsNullOrWhiteSpace(value)) throw new InvalidOperationException("Enter an IP address or CIDR.");
            var cidr = IPAddress.TryParse(value.Trim(), out var ip)
                ? new System.Net.IPNetwork(ip, ip.AddressFamily == AddressFamily.InterNetwork ? 32 : 128)
                : System.Net.IPNetwork.TryParse(value.Trim(), out var parsed) ? parsed : throw new InvalidOperationException("Enter an IP address or a network in CIDR notation.");
            if (cidr.BaseAddress.ScopeIdIfV6() != 0 || !(PrivateNetworks.Any(n => n.Contains(cidr.BaseAddress) && cidr.PrefixLength >= n.PrefixLength) || allowPublic && PublicAddress(cidr.BaseAddress) && cidr.PrefixLength > 0))
                throw new InvalidOperationException(allowPublic ? "Enter an explicit source address or network prefix." : "Choose a private LAN or VPN network, including its prefix length.");
            return cidr.ToString();
        }).Distinct().ToArray();
    }

    private static bool PublicAddress(IPAddress address) =>
        address.AddressFamily == AddressFamily.InterNetwork
            ? !IPAddress.IsLoopback(address) && address.GetAddressBytes()[0] is > 0 and < 224 && !System.Net.IPNetwork.Parse("169.254.0.0/16").Contains(address)
            : System.Net.IPNetwork.Parse("2000::/3").Contains(address);

    public static IReadOnlyList<(string Name,string Address,string Network)> Interfaces(bool includePublic = false) =>
        NetworkInterface.GetAllNetworkInterfaces().Where(n => n.OperationalStatus == OperationalStatus.Up &&
            !n.Name.StartsWith("docker") && !n.Name.StartsWith("br-") && !n.Name.StartsWith("veth"))
        .SelectMany(n => n.GetIPProperties().UnicastAddresses.Where(a => (PrivateNetworks.Any(p => p.Contains(a.Address)) || includePublic && PublicAddress(a.Address)))
            .Select(a =>
            {
                var bytes = a.Address.GetAddressBytes();
                for (var i = a.PrefixLength; i < bytes.Length * 8; i++) bytes[i / 8] &= (byte)~(128 >> (i % 8));
                return (n.Name, a.Address.ToString(), new System.Net.IPNetwork(new IPAddress(bytes), a.PrefixLength).ToString());
            })).ToArray();
}

public sealed class ProxyGatewayRepairRequiredException(Guid gatewayId)
    : InvalidOperationException("The gateway is missing a required port binding or firewall entry. Review the restart before saving.")
{
    public Guid GatewayId { get; } = gatewayId;
}

public sealed record HomeLabProxyObservation(string? ExitIp, DateTimeOffset? TestedAtUtc, DateTimeOffset? CertificateExpiryUtc,
    int? ActiveConnections, long? ClientBytesReceived, long? ClientBytesSent);

internal static class ProxyAddressExtensions
{
    internal static long ScopeIdIfV6(this IPAddress address) => address.AddressFamily == AddressFamily.InterNetworkV6 ? address.ScopeId : 0;
}
