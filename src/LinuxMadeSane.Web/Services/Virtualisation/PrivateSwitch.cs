// Copyright (c) 2026 LMS Developer. See LICENSE.md.
using System.Net;
using System.Xml.Linq;

namespace LinuxMadeSane.Web.Services.Virtualisation;

// A private segment has no forward element, no DNS and no dynamic pool. Every
// adapter has one reserved address and a mandatory libvirt filter at boot.
internal sealed record PrivateSwitch(Guid Id, string Name, string Prefix)
{
    internal string Bridge => $"lmsp{Id:N}"[..14];
    internal string Filter => $"lms-private-{Id:N}";
    internal string Mac(int n) => $"02:{Id.ToByteArray()[0]:x2}:{Id.ToByteArray()[1]:x2}:{Id.ToByteArray()[2]:x2}:{Id.ToByteArray()[3]:x2}:{n:x2}";
    internal string Address(int n) => $"{Prefix}.{n}";
    internal static bool Reserved(NetworkInfo net) => net.Bridge.StartsWith("lmsp", StringComparison.Ordinal);
    internal static string Subnet(string range)
    {
        if (!IPNetwork.TryParse(range, out var value) || value.PrefixLength != 24 ||
            value.BaseAddress.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork ||
            range != value.ToString() || !new[] { "10.0.0.0/8", "172.16.0.0/12", "192.168.0.0/16" }
                .Any(x => IPNetwork.Parse(x).Contains(value.BaseAddress)))
            throw new InvalidOperationException("Choose a private IPv4 network ending in .0/24.");
        return range[..^5];
    }
    internal static PrivateSwitch From(NetworkInfo net)
    {
        if (!Reserved(net) || net.Mode != "No forwarding" || net.Subnets.Length != 1)
            throw new InvalidOperationException("Check the private network before using it.");
        var range = net.Subnets[0];
        if (!range.EndsWith(".1/24", StringComparison.Ordinal))
            throw new InvalidOperationException("Private network address changed.");
        return new(net.Id, net.Name, Subnet(range[..^5] + ".0/24"));
    }
    internal XElement Network() => new("network", new XElement("name", Name), new XElement("uuid", Id),
        new XElement("bridge", new XAttribute("name", Bridge), new XAttribute("stp","on"), new XAttribute("delay",0)),
        new XElement("mac", new XAttribute("address", Mac(1))),
        new XElement("dns", new XAttribute("enable", "no")),
        new XElement("ip", new XAttribute("address", Address(1)), new XAttribute("prefix",24),
            new XElement("dhcp", Enumerable.Range(2, 32).Select(n => new XElement("host",
                new XAttribute("mac", Mac(n)), new XAttribute("ip", Address(n)))))));

    // Only broadcast DHCP and correctly addressed peer traffic can leave a tap.
    // Drop other Ethernet types (including IPv6, VLAN and router advertisements).
    internal XElement Rules() => XElement.Parse($"""
        <filter name="{Filter}" chain="root">
          <uuid>{Id}</uuid>
          <rule action="drop" direction="out" priority="100"><mac match="no" srcmacaddr="$MAC"/></rule>
          <rule action="drop" direction="out" priority="110"><ip protocol="udp" srcportstart="67"/></rule>
          <rule action="accept" direction="out" priority="120"><ip srcipaddr="0.0.0.0" dstipaddr="255.255.255.255" protocol="udp" srcportstart="68" dstportstart="67"/></rule>
          <rule action="accept" direction="out" priority="130"><ip srcipaddr="$IP" dstipaddr="{Address(1)}" protocol="udp" srcportstart="68" dstportstart="67"/></rule>
          <rule action="accept" direction="in" priority="140"><ip srcipaddr="{Address(1)}" protocol="udp" srcportstart="67" dstportstart="68"/></rule>
          <rule action="accept" direction="out" priority="200"><arp arpsrcmacaddr="$MAC" arpsrcipaddr="$IP"/></rule>
          <rule action="accept" direction="in" priority="210"><arp arpdstipaddr="$IP"/></rule>
          <rule action="drop" direction="out" priority="215"><ip dstipaddr="{Address(1)}"/></rule>
          <rule action="drop" direction="in" priority="216"><ip srcipaddr="{Address(1)}"/></rule>
          <rule action="accept" direction="out" priority="220"><ip dstmacaddr="52:54:00:00:00:00" dstmacmask="ff:ff:ff:00:00:00" srcipaddr="$IP" dstipaddr="{Address(0)}" dstipmask="24"/></rule>
          <rule action="accept" direction="in" priority="230"><ip dstmacaddr="$MAC" srcipaddr="{Address(0)}" srcipmask="24" dstipaddr="$IP"/></rule>
          <rule action="drop" direction="inout" priority="1000"><mac/></rule>
        </filter>
        """);

    internal bool Matches(XElement net, XElement rules)
    {
        var copy = new XElement(net);
        copy.Attribute("connections")?.Remove();
        var expected = Network();
        var reservations = copy.Descendants("host").ToArray();
        if (reservations.Length != 32 || reservations.Select(x => (string?)x.Attribute("mac")).Distinct().Count() != 32) return false;
        foreach (var (saved, original) in reservations.Zip(expected.Descendants("host")))
        {
            var mac = (string?)saved.Attribute("mac");
            if (GuestMac(mac)) original.SetAttributeValue("mac", mac);
        }
        return XNode.DeepEquals(copy, expected) && XNode.DeepEquals(rules, Rules());
    }

    private static bool GuestMac(string? value) => value != null &&
        System.Text.RegularExpressions.Regex.IsMatch(value, @"\A52:54:00(:[0-9a-f]{2}){3}\z");

    internal async Task<XElement> Verify(VirtualCommand cmd)
    {
        var network = XElement.Parse(await cmd.Virsh("net-dumpxml", Id.ToString()));
        var rules = XElement.Parse(await cmd.Virsh("nwfilter-dumpxml", Filter));
        var saved = XElement.Parse(await cmd.Virsh("net-dumpxml", Id.ToString(), "--inactive"));
        if (!Matches(network, rules) || !Matches(saved, rules) || !XNode.DeepEquals(network.Element("ip"), saved.Element("ip")))
            throw new InvalidOperationException("Private network or filter changed. Leave this machine disconnected and check libvirt.");
        return network;
    }

    internal XElement Adapter(int n)
    {
        if (n is < 2 or > 33) throw new InvalidOperationException("This private network is full.");
        return new XElement("interface", new XAttribute("type","network"),
            new XElement("mac", new XAttribute("address", Mac(n))),
            new XElement("source", new XAttribute("network", Name)),
            new XElement("model", new XAttribute("type","virtio")),
            new XElement("filterref", new XAttribute("filter", Filter),
                new XElement("parameter", new XAttribute("name","IP"), new XAttribute("value", Address(n)))));
    }

    internal bool Valid(XElement nic) => Enumerable.Range(2,32).Any(n =>
        ((string?)nic.Element("mac")?.Attribute("address") == Mac(n) || GuestMac((string?)nic.Element("mac")?.Attribute("address"))) &&
        (string?)nic.Element("source")?.Attribute("network") == Name &&
        XNode.DeepEquals(nic.Element("filterref"), Adapter(n).Element("filterref")));

    internal int Slot(XElement network, string mac)
    {
        if (!GuestMac(mac)) throw new InvalidOperationException("Select an LMS VirtIO adapter with its original address.");
        var reservations = network.Descendants("host").ToArray();
        string? At(int i) => (string?)reservations[i-2].Attribute("mac");
        var slots = Enumerable.Range(2,32);
        int known = slots.FirstOrDefault(n => At(n) == mac);
        return known > 0 ? known : slots.FirstOrDefault(n => At(n) == Mac(n));
    }

    internal async Task Reserve(VirtualCommand cmd, string mac, int slot)
    {
        var network = await Verify(cmd);
        if (slot != Slot(network, mac)) throw new InvalidOperationException("The reservations changed.");
        var entry = network.Descendants("host").ElementAt(slot-2);
        if ((string?)entry.Attribute("mac") == mac) return;
        entry.SetAttributeValue("mac", mac);
        await cmd.Virsh("net-update", Id.ToString(), "modify", "ip-dhcp-host", entry.ToString(), "--live", "--config");
        if (!(await Verify(cmd)).Descendants("host").Any(h => XNode.DeepEquals(h, entry)))
            throw new InvalidOperationException("Could not verify the guest address reservation.");
    }
}

public sealed partial class NetworkPlanner
{
    private async Task CreatePrivate(NetworkRequest request, Guid id, CancellationToken token)
    {
        var cmd = new VirtualCommand(runner, token);
        var net = new PrivateSwitch(id, request.Name, PrivateSwitch.Subnet(request.PrivateRange!));
        if (id == Guid.Empty || Lines(await cmd.Virsh("net-list", "--all", "--name")).Contains(net.Name)
            || Lines(await cmd.Virsh("net-list", "--all", "--uuid")).Contains(id.ToString()) ||
            (await cmd.Virsh("nwfilter-list")).Contains(net.Filter))
            throw new InvalidOperationException("The network or filter already exists.");
        Task<string> Define(string verb, XElement xml) => cmd.Run("virsh",
            ["--connect", "qemu:///system", verb, "/dev/stdin", "--validate"], "Register private network settings",
            input: xml.ToString(SaveOptions.DisableFormatting));
        await Define("nwfilter-define", net.Rules());
        bool defined = false;
        try
        {
            await Define("net-define", net.Network());
            defined = true;
            await net.Verify(cmd);
            await cmd.Virsh("net-start", id.ToString());
            await cmd.Virsh("net-autostart", id.ToString());
            if (!Lines(await cmd.Virsh("net-list", "--autostart", "--uuid")).Contains(id.ToString()))
                throw new InvalidOperationException("The network did not start.");
            await net.Verify(cmd);
        }
        catch (Exception failure)
        {
            using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            var revert = new VirtualCommand(runner, cleanup.Token);
            if (defined)
            {
                await net.Verify(revert);
                if (Lines(await revert.Virsh("net-list", "--uuid")).Contains(id.ToString()))
                    await StopIfUnusedAsync(XElement.Parse(await revert.Virsh("net-dumpxml", id.ToString())), id.ToString(), cleanup.Token);
                await revert.Virsh("net-undefine", id.ToString());
            }
            if (!Lines(await revert.Virsh("net-list", "--all", "--uuid")).Contains(id.ToString()) &&
                XNode.DeepEquals(XElement.Parse(await revert.Virsh("nwfilter-dumpxml", net.Filter)), net.Rules()))
                await revert.Virsh("nwfilter-undefine", net.Filter);
            throw new InvalidOperationException("Private network setup failed. Refresh before retrying.", failure);
        }
    }
}
