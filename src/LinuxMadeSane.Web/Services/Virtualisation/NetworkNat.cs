// Copyright (c) 2026 LMS Developer. See LICENSE.md.
using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Xml.Linq;
using LinuxMadeSane.Core.Models.RdpOptimizer;

namespace LinuxMadeSane.Web.Services.Virtualisation;

public sealed partial class NetworkPlanner
{
    private static string NatBridge(Guid id) => $"lmsn{id:N}"[..14];

    private static bool NatSubnet(string range, out IPNetwork network)
    {
        if (!IPNetwork.TryParse(range, out network) || network.BaseAddress.AddressFamily != AddressFamily.InterNetwork ||
            network.PrefixLength is < 16 or > 30 || range != network.ToString()) return false;
        return network.BaseAddress.GetAddressBytes() is [10, ..] or [172, >= 16 and <= 31, ..] or [192, 168, ..];
    }

    private static uint AddressNumber(IPAddress ip) => BinaryPrimitives.ReadUInt32BigEndian(ip.GetAddressBytes());
    private static uint Broadcast(IPNetwork network) =>
        AddressNumber(network.BaseAddress) + (1u << (32 - network.PrefixLength)) - 1;

    public static (string Gateway, string DhcpStart, string DhcpEnd)? NatDefaults(string range)
    {
        if (!NatSubnet(range, out var network)) return null;
        static string Address(uint value) => $"{value >> 24}.{(value >> 16) & 255}.{(value >> 8) & 255}.{value & 255}";
        var first = AddressNumber(network.BaseAddress);
        return (Address(first + 1), Address(first + (network.PrefixLength <= 24 ? 100u : 2u)), Address(Broadcast(network) - 1));
    }

    private static IPNetwork CheckNat(NetworkRequest request)
    {
        if (request.Bridge != "" || request.PrivateRange != null || request.StartDefaultId.HasValue ||
            !NatSubnet(request.NatRange!, out var network))
            throw new InvalidOperationException("Choose a private IPv4 subnet from /16 to /30, such as 192.168.50.0/24.");
        uint CheckAddress(string? text)
        {
            if (!IPAddress.TryParse(text, out var ip) || ip.AddressFamily != AddressFamily.InterNetwork ||
                ip.ToString() != text || !network.Contains(ip) ||
                ip.Equals(network.BaseAddress) || AddressNumber(ip) == Broadcast(network))
                throw new InvalidOperationException("Choose the gateway and both DHCP addresses inside the subnet. Leave out the network and broadcast addresses.");
            return AddressNumber(ip);
        }
        var gateway = CheckAddress(request.Gateway);
        var start = CheckAddress(request.DhcpStart);
        var end = CheckAddress(request.DhcpEnd);
        if (end < start || start <= gateway && gateway <= end)
            throw new InvalidOperationException("Put the lower DHCP address first and keep the gateway outside the DHCP range.");
        return network;
    }

    private async Task<string> ReviewNatAsync(NetworkRequest request, HostInventory host, CancellationToken token)
    {
        var subnet = CheckNat(request);
        if (!NetworkRanges.Complete(host))
            throw new InvalidOperationException("LMS could not check all host, Docker and virtual networks. Refresh before creating a shared network.");
        if (NetworkRanges.Known(host).FirstOrDefault(n => NetworkRanges.Overlaps(n, request.NatRange!)) is string conflict)
            throw new InvalidOperationException($"This subnet overlaps {conflict}. Choose another range.");
        var forwarding = await RunAsync(new LinuxCommandRequest("cat", ["/proc/sys/net/ipv4/ip_forward"],
            false, TimeSpan.FromSeconds(4), "Check IPv4 forwarding"), token);
        if (forwarding.Trim() != "1")
            throw new InvalidOperationException("IPv4 forwarding is off. Check the server’s routing policy before creating a NAT network.");
        return $"Create and start shared NAT network {request.Name} on {subnet} and start it at boot. " +
            $"Gateway and DNS {request.Gateway}. DHCP assigns {request.DhcpStart} to {request.DhcpEnd}. " +
            "Libvirt adds a virtual bridge and forwarding and firewall rules. Guests can reach one another and may reach this server, the LAN and the internet. " +
            "No physical adapter or existing machine is changed.";
    }

    internal static bool ManagedNat(XElement xml, Guid id)
    {
        if (id == Guid.Empty || xml.Element("name")?.Value is not { Length: > 0 } name ||
            xml.Element("ip") is not XElement ip || ip.Element("dhcp")?.Element("range") is not XElement range ||
            !IPAddress.TryParse((string?)ip.Attribute("address"), out var gateway) ||
            gateway.AddressFamily != AddressFamily.InterNetwork ||
            !int.TryParse((string?)ip.Attribute("prefix"), out var prefix) || prefix is < 16 or > 30) return false;
        var request = new NetworkRequest(name, "", NatRange: new IPNetwork(gateway, prefix).ToString(),
            Gateway: gateway.ToString(), DhcpStart: (string?)range.Attribute("start"), DhcpEnd: (string?)range.Attribute("end"));
        try { return SameDefinition(xml, NatDefinition(request, id)); }
        catch (InvalidOperationException) { return false; }
    }

    private static XElement NatDefinition(NetworkRequest request, Guid id)
    {
        var subnet = CheckNat(request);
        var bytes = id.ToByteArray();
        var mac = $"02:{bytes[0]:x2}:{bytes[1]:x2}:{bytes[2]:x2}:{bytes[3]:x2}:{bytes[4]:x2}";
        return new XElement("network", new XElement("name", request.Name), new XElement("uuid", id), Marker(id),
            new XElement("forward", new XAttribute("mode", "nat")),
            new XElement("bridge", new XAttribute("name", NatBridge(id)), new XAttribute("stp", "on"), new XAttribute("delay", 0)),
            new XElement("mac", new XAttribute("address", mac)),
            new XElement("ip", new XAttribute("address", request.Gateway!), new XAttribute("prefix", subnet.PrefixLength),
                new XElement("dhcp", new XElement("range", new XAttribute("start", request.DhcpStart!), new XAttribute("end", request.DhcpEnd!)))));
    }
}
