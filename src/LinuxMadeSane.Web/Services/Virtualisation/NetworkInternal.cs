// Copyright (c) 2026 LMS Developer. See LICENSE.md.
using System.Text.Json;
using System.Xml.Linq;

namespace LinuxMadeSane.Web.Services.Virtualisation;

public sealed partial class NetworkPlanner
{
    // Deliberately distinct from the filtered, single-adapter private network.
    // An internal switch must allow a guest router to supply DHCP and forward packets.
    internal static string ReviewInternal(NetworkRequest request)
    {
        if (!request.InternalLan || request.Uplink != null || request.Bridge != "" || request.StartDefaultId.HasValue ||
            request.PrivateRange != null || request.NatRange != null || request.Gateway != null ||
            request.DhcpStart != null || request.DhcpEnd != null)
            throw new InvalidOperationException("Choose an internal LAN without a host adapter or host address settings.");
        return $"Create internal LAN {request.Name} and start it at boot. " +
            "LMS connects the guests to each other without a physical uplink or host IP. " +
            "Set up DHCP and DNS on your firewall VM or assign addresses inside the guests. " +
            "A guest with a second adapter can pass traffic to another network. " +
            "Check its firewall rules before connecting the WAN.";
    }

    internal static string InternalBridge(Guid id) => $"lmsi{id:N}"[..14];

    internal static XElement InternalDefinition(string name, Guid id)
    {
        var bytes = id.ToByteArray();
        var mac = $"02:{bytes[0]:x2}:{bytes[1]:x2}:{bytes[2]:x2}:{bytes[3]:x2}:{bytes[4]:x2}";
        return new XElement("network", new XElement("name", name), new XElement("uuid", id), Marker(id),
            new XElement("bridge", new XAttribute("name", InternalBridge(id)), new XAttribute("stp", "on"), new XAttribute("delay", 0)),
            new XElement("mac", new XAttribute("address", mac)),
            new XElement("dns", new XAttribute("enable", "no")));
    }

    internal static bool ManagedInternal(XElement xml, Guid id) =>
        id != Guid.Empty && xml.Element("name")?.Value is { Length: > 0 } name &&
        SameDefinition(xml, InternalDefinition(name, id));

    // Host administrators can add an address or connect an uplink outside libvirt.
    // Check the actual bridge before relying on an otherwise matching XML definition.
    internal static async Task VerifyInternalAsync(VirtualCommand cmd, Guid id)
    {
        var bridge = InternalBridge(id);
        var addresses = await cmd.Run("ip", ["-j", "address", "show", "dev", bridge], "Check internal LAN addresses", 5);
        var ports = await cmd.Run("ip", ["-j", "-d", "link", "show", "master", bridge], "Check internal LAN adapters", 5);
        using var devices = JsonDocument.Parse(addresses);
        using var links = JsonDocument.Parse(ports);
        if (devices.RootElement.EnumerateArray().ToArray() is not [var device] ||
            device.GetProperty("ifname").GetString() != bridge || device.TryGetProperty("master", out _) ||
            device.GetProperty("addr_info").GetArrayLength() != 0 ||
            // Ubuntu 24.04 iproute2 may emit {} placeholders for unrelated links
            // excluded by "master". Ignore only those completely empty objects.
            links.RootElement.EnumerateArray().Where(port => port.EnumerateObject().Any()).Any(port =>
                port.GetProperty("master").GetString() != bridge ||
                !port.TryGetProperty("linkinfo", out var info) ||
                !info.TryGetProperty("info_kind", out var kind) || kind.GetString() != "tun" ||
                !info.TryGetProperty("info_data", out var data) ||
                !data.TryGetProperty("type", out var type) || type.GetString() != "tap"))
            throw new InvalidOperationException("Check the internal LAN. Its bridge must have no host addresses and only guest adapters.");
    }
}
