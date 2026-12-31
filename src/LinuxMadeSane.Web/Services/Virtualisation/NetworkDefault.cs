// Copyright (c) 2026 LMS Developer. See LICENSE.md.
using System.Text.RegularExpressions;
using System.Xml.Linq;
using LinuxMadeSane.Core.Models.RdpOptimizer;

namespace LinuxMadeSane.Web.Services.Virtualisation;

public sealed partial class NetworkPlanner
{
    private const string DefaultSubnet = "192.168.122.0/24";

    public static bool DefaultCandidate(NetworkInfo network, HostInventory host) =>
        host.Distribution == "ubuntu" && network is { Active: false, Name: "default", Mode: "nat", Bridge: "virbr0" }
        && network.Id != Guid.Empty;

    private async Task<string> ReviewDefaultAsync(NetworkRequest request, HostInventory host, CancellationToken token)
    {
        var network = host.Networks.SingleOrDefault(n => n.Id == request.StartDefaultId);
        if (network == null || !DefaultCandidate(network, host) ||
            network.Name != request.Name || network.Bridge != request.Bridge)
            throw new InvalidOperationException("Refresh the network list. The Ubuntu default network is no longer available to start.");
        if (!NetworkRanges.Complete(host))
            throw new InvalidOperationException("LMS could not check all host, Docker and guest routes. Refresh before starting this network.");
        var otherRanges = host.Routes.Concat(host.DockerNetworks)
            .Concat(host.Networks.Where(n => n.Id != network.Id).SelectMany(n => n.Subnets));
        if (host.Bridges.Contains(network.Bridge) || host.Networks.Any(n => n.Id != network.Id && n.Bridge == network.Bridge)
            || otherRanges.Any(range => NetworkRanges.Overlaps(DefaultSubnet, range)))
            throw new InvalidOperationException("Another network already uses virbr0 or part of 192.168.122.0/24. Leave this network stopped.");
        var forwarding = await RunAsync(new LinuxCommandRequest("cat", ["/proc/sys/net/ipv4/ip_forward"],
            false, TimeSpan.FromSeconds(4), "Check IPv4 forwarding"), token);
        if (forwarding.Trim() != "1")
            throw new InvalidOperationException("IPv4 forwarding is off. Ask your administrator to review routing before starting NAT. LMS leaves this host setting unchanged.");
        var id = network.Id.ToString();
        if (!Lines(await VirshAsync(token, "net-list", "--inactive", "--persistent", "--uuid")).Contains(id))
            throw new InvalidOperationException("Refresh the network list. The default network must be saved and stopped.");
        await VerifyDefaultAsync(id, token);
        return "Start the existing default NAT network on virbr0 (192.168.122.0/24). " +
               "Guests may reach the internet, this server, your LAN and other guests. " +
               "Libvirt starts DHCP and DNS and sets up forwarding and firewall rules. " +
               "IPv4 forwarding is already enabled and will stay on. " +
               "LMS leaves physical interfaces and automatic startup unchanged.";
    }

    // A familiar name is not proof that this is the stock Ubuntu network. Reject
    // custom forwarding devices, additional routes, DNS options and IPv6.
    private async Task<XElement> VerifyDefaultAsync(string id, CancellationToken token)
    {
        var xml = XElement.Parse(await VirshAsync(token, "net-dumpxml", id));
        if (!StandardDefinition(xml, id))
            throw new InvalidOperationException("This network has custom settings. LMS can only start Ubuntu’s standard default network.");
        return xml;
    }

    private static bool StandardDefinition(XElement xml, string id)
    {
        var mac = (string?)xml.Element("mac")?.Attribute("address");
        if (mac == null || !Regex.IsMatch(mac, @"\A52:54:00(:[0-9a-fA-F]{2}){3}\z")) return false;
        var copy = new XElement(xml);
        copy.Attribute("connections")?.Remove();
        var stock = XElement.Parse($"""
            <network>
              <name>default</name>
              <uuid>{id}</uuid>
              <forward mode="nat"><nat><port start="1024" end="65535"/></nat></forward>
              <bridge name="virbr0" stp="on" delay="0"/>
              <mac address="{mac}"/>
              <ip address="192.168.122.1" netmask="255.255.255.0">
                <dhcp><range start="192.168.122.2" end="192.168.122.254"/></dhcp>
              </ip>
            </network>
            """);
        // Older packages omit explicit source port selection.
        if (copy.Element("forward")?.HasElements == false) stock.Element("forward")!.RemoveNodes();
        return XNode.DeepEquals(copy, stock);
    }

    private async Task StartDefaultAsync(Guid uuid, CancellationToken token)
    {
        var id = uuid.ToString();
        // Only a confirmed successful start allows us to compensate. A concurrent
        // start or an interrupted command is not proof we own the active state.
        await VirshAsync(token, "net-start", id);
        try
        {
            if (!Lines(await VirshAsync(token, "net-list", "--uuid")).Contains(id))
                throw new InvalidOperationException("Libvirt did not confirm activation.");
            await VerifyDefaultAsync(id, token);
        }
        catch (Exception failure)
        {
            try
            {
                using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(30));
                var ct = cleanup.Token;
                if (Lines(await VirshAsync(ct, "net-list", "--uuid")).Contains(id))
                    await StopIfUnusedAsync(await VerifyDefaultAsync(id, ct), id, ct);
                if (!Lines(await VirshAsync(ct, "net-list", "--inactive", "--persistent", "--uuid")).Contains(id))
                    throw new InvalidOperationException("Could not verify the stopped network.");
            }
            catch (Exception rollback)
            {
                throw new InvalidOperationException("Could not safely restore the default network. Check its status in libvirt before retrying.",
                    new AggregateException(failure, rollback));
            }
            throw new InvalidOperationException("Activation could not be verified. The default network is stopped. Its saved settings are unchanged.", failure);
        }
    }
}
