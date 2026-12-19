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
    string Username = "", string CertificateHost = "", bool PublicAccess = false, bool RequestCertificate = false)
{
    public const string AppId = "proxy-server";
    public const string ConfigurationKey = "lms-proxy-settings";
    public const string ImageTag = "3.3.3@sha256:f266f957c6e4f8d433ed23202a5745fa4969d08f3f0ef034fb9357345e16ad67";
    public const string Image = "gogost/gost:" + ImageTag;
    public IEnumerable<HomeLabPortManifest> Listeners()
    {
        if (HttpPort > 0) yield return new(CertificateHost.Length > 0 ? "https" : "http", HttpPort, Primary: true, HostBindingAddress: Address);
        if (SocksPort > 0) yield return new("socks5", SocksPort, Primary: HttpPort == 0, HostBindingAddress: Address);
    }

    public static HomeLabProxySettings Read(IReadOnlyDictionary<string,string> values)
    {
        if (!values.TryGetValue(ConfigurationKey, out var json) || json.Length > 8192)
            throw new InvalidOperationException("Choose the listener and allowed networks in Proxy Servers.");
        return (JsonSerializer.Deserialize<HomeLabProxySettings>(json) ?? throw new InvalidOperationException("Proxy settings are missing.")).Validate();
    }

    public HomeLabProxySettings Validate()
    {
        if (!IPAddress.TryParse(Address, out var address) || !(PrivateNetworks.Any(n => n.Contains(address)) || PublicAccess && PublicAddress(address)) || address.ScopeIdIfV6() != 0)
            throw new InvalidOperationException("Select a private LAN or VPN interface address.");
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
        return this with { Address = address.ToString(), Sources = sources, InternalDestinations = Networks(InternalDestinations) };
    }

    private static readonly System.Net.IPNetwork[] PrivateNetworks =
        new[] { "10.0.0.0/8", "172.16.0.0/12", "192.168.0.0/16", "100.64.0.0/10", "fc00::/7" }.Select(System.Net.IPNetwork.Parse).ToArray();

    private static string[] Networks(string[]? values, bool allowPublic = false)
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

public sealed record HomeLabProxyObservation(string? ExitIp, DateTimeOffset? TestedAtUtc, DateTimeOffset? CertificateExpiryUtc,
    int? ActiveConnections, long? ClientBytesReceived, long? ClientBytesSent);

internal static class ProxyAddressExtensions
{
    internal static long ScopeIdIfV6(this IPAddress address) => address.AddressFamily == AddressFamily.InterNetworkV6 ? address.ScopeId : 0;
}
