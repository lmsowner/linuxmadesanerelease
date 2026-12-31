// Copyright (c) 2026 LMS Developer. See LICENSE.md.
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using LinuxMadeSane.Core.Models.RdpOptimizer;

namespace LinuxMadeSane.Web.Services.Virtualisation;

public sealed record WiredUplink(string Name, string Mac);

public sealed partial class NetworkPlanner
{
    private static bool ValidUplink(WiredUplink port) =>
        port.Name is { } name && InterfaceName(name) &&
        port.Mac is { } mac && mac != "00:00:00:00:00:00" &&
        Regex.IsMatch(mac, @"\A[0-9a-f][02468ace](:[0-9a-f]{2}){5}\z");

    internal static WiredUplink[] Uplinks(string? linksJson) => Uplinks(linksJson, name =>
    {
        var path = $"/sys/class/net/{name}";
        return Directory.Exists($"{path}/device") && !Directory.Exists($"{path}/wireless") &&
            !Directory.Exists($"{path}/phy80211") && !Directory.Exists($"{path}/master");
    });

    // A physical Ethernet device presented to a nested host is eligible too.
    // Never turn a bridge port, tunnel, Wi-Fi device or Docker link into an uplink.
    internal static WiredUplink[] Uplinks(string? linksJson, Func<string, bool> wired)
    {
        if (string.IsNullOrWhiteSpace(linksJson)) return [];
        try
        {
            using var doc = JsonDocument.Parse(linksJson);
            if (doc.RootElement.ValueKind != JsonValueKind.Array) return [];
            var ports = new List<WiredUplink>();
            foreach (var link in doc.RootElement.EnumerateArray())
            {
                if (link.ValueKind != JsonValueKind.Object ||
                    !link.TryGetProperty("ifname", out var item) || item.GetString() is not string name ||
                    !link.TryGetProperty("address", out var mac) || mac.GetString() is not string address ||
                    !link.TryGetProperty("link_type", out var type) || type.GetString() != "ether" ||
                    !link.TryGetProperty("operstate", out var state) || state.GetString() != "UP" ||
                    link.TryGetProperty("linkinfo", out _) || link.TryGetProperty("master", out _) ||
                    link.TryGetProperty("link", out _) || link.TryGetProperty("link_index", out _) ||
                    !link.TryGetProperty("flags", out var flags) || flags.ValueKind != JsonValueKind.Array ||
                    !flags.EnumerateArray().Any(f => f.GetString() == "UP") ||
                    !flags.EnumerateArray().Any(f => f.GetString() == "LOWER_UP")) continue;
                var port = new WiredUplink(name, address.ToLowerInvariant());
                if (ValidUplink(port) && wired(name)) ports.Add(port);
            }
            return ports.GroupBy(port => port.Name).Where(group => group.Count() == 1)
                .Select(group => group.Single()).OrderBy(port => port.Name, StringComparer.Ordinal).ToArray();
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException) { return []; }
    }

    private async Task<string> ReviewUplinkAsync(NetworkRequest request, HostInventory host, CancellationToken token)
    {
        if (request.Uplink is not { } port || !ValidUplink(port) || request.Bridge != "" ||
            request.InternalLan || request.PrivateRange != null || request.NatRange != null || request.StartDefaultId != null ||
            !host.WiredUplinks.Contains(port) || host.Networks.Any(n => n.Uplink?.Name == port.Name))
            throw new InvalidOperationException("Choose an available wired adapter or reuse its existing virtual network.");
        var links = await RunAsync(new LinuxCommandRequest("ip", ["-j", "-d", "link", "show"], false,
            TimeSpan.FromSeconds(5), "Check wired network adapter"), token);
        if (!Uplinks(links).Contains(port))
            throw new InvalidOperationException("The wired adapter changed or went offline. Refresh and check its address.");
        return $"Create {request.Name} on {port.Name} ({port.Mac}) and start it at boot. " +
            "Each connected VM has its own MAC address on the physical network. Other devices can reach it directly. " +
            "Use that network’s DHCP or set an address inside the VM. The switch or outer hypervisor must allow extra MAC addresses. " +
            "The host normally cannot reach the guest through this adapter. Keep console access. " +
            "LMS leaves the host adapter, addresses and routes unchanged.";
    }

    // libvirt serialises both forward/@dev and its first interface. Pin the MAC in
    // LMS metadata so a renamed or replaced host card cannot silently be selected.
    internal static XElement UplinkDefinition(NetworkRequest request, Guid id)
    {
        if (request.Uplink is not { } port || !ValidUplink(port))
            throw new InvalidOperationException("Choose a wired network adapter.");
        var marker = Marker(id);
        marker.Elements().Single().SetAttributeValue("uplinkMac", port.Mac);
        return new XElement("network", new XElement("name", request.Name), new XElement("uuid", id), marker,
            new XElement("forward", new XAttribute("dev", port.Name), new XAttribute("mode", "bridge"),
                new XElement("interface", new XAttribute("dev", port.Name))));
    }

    internal static WiredUplink? ManagedUplink(XElement xml, Guid id)
    {
        if (id == Guid.Empty || xml.Element("name")?.Value is not { Length: > 0 } name ||
            (string?)xml.Element("forward")?.Attribute("dev") is not string adapter ||
            (string?)xml.Element("metadata")?.Element(XName.Get("managed", "urn:linuxmadesane:virtualisation:1"))
                ?.Attribute("uplinkMac") is not string mac) return null;
        var port = new WiredUplink(adapter, mac);
        if (!ValidUplink(port)) return null;
        var copy = new XElement(xml);
        // Active macvtap ports also carry a transient count on the interface.
        copy.Element("forward")?.Element("interface")?.Attribute("connections")?.Remove();
        return SameDefinition(copy, UplinkDefinition(new NetworkRequest(name, "", Uplink: port), id)) ? port : null;
    }

    internal static void CheckUplink(XElement xml, NetworkInfo net, HostInventory host)
    {
        if (net is not { Mode: "bridge", Bridge: "", Active: true, Uplink: { } port } ||
            xml.Element("name")?.Value != net.Name || ManagedUplink(xml, net.Id) != port ||
            !host.WiredUplinks.Contains(port))
            throw new InvalidOperationException("The physical network or its adapter changed. Refresh and check the wired connection.");
    }
}
