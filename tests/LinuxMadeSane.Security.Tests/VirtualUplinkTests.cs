// Copyright (c) 2026 LMS Developer. See LICENSE.md.
using System.Xml.Linq;
using LinuxMadeSane.Core.Abstractions;
using LinuxMadeSane.Core.Models.RdpOptimizer;
using LinuxMadeSane.Web.Services.Virtualisation;

namespace LinuxMadeSane.Tests;

public sealed class VirtualUplinkTests
{
    private static readonly WiredUplink Port = new("ens160", "00:50:56:01:02:03");
    private static readonly HostInventory Host = new("Ubuntu", "ubuntu", "x86_64", true, true, "yes",
        2, 4000, 2400, 100, 50, [], [], "ufw", [], [], [], true, [], [], [], [])
        { WiredUplinks = [Port], GuestInventoryComplete = true };
    private static readonly NetworkRequest Request = new("external", "", Uplink: Port);
    private const string Ethernet = """
        [{"ifname":"ens160","flags":["UP","LOWER_UP"],"operstate":"UP","link_type":"ether","address":"00:50:56:01:02:03"}]
        """;

    [Fact]
    public void LiveAdapterMustResolveToTheRequestedNetworkCard()
    {
        const string mac = "52:54:00:01:02:03";
        var net = new NetworkInfo("lan", "bridge", [], "", true) { Uplink = Port };
        var nic = XElement.Parse($"<interface type='direct'><mac address='{mac}'/><source network='lan' dev='ens160' mode='bridge'/></interface>");
        Assert.True(GuestDevices.SameAdapter(nic, net, mac, true));
        Assert.False(GuestDevices.SameAdapter(nic, net, mac, false));
        Assert.False(GuestDevices.SameAdapter(nic, net, Port.Mac, true));
        Assert.False(GuestDevices.SameAdapter(nic, net with { Name = "wan" }, mac, true));
        Assert.False(GuestDevices.SameAdapter(nic, net with { Uplink = Port with { Name = "eth1" } }, mac, true));
        nic.Element("source")!.SetAttributeValue("mode", "passthrough");
        Assert.False(GuestDevices.SameAdapter(nic, net, mac, true));
        var bridge = net with { Uplink = null, Bridge = "br0" };
        var bridged = XElement.Parse($"<interface type='bridge'><mac address='{mac}'/><source network='lan' bridge='br0'/></interface>");
        Assert.True(GuestDevices.SameAdapter(bridged, bridge, mac, true));
        Assert.False(GuestDevices.SameAdapter(bridged, bridge, mac, false));
        Assert.False(GuestDevices.SameAdapter(bridged, bridge with { Bridge = "br1" }, mac, true));
    }

    [Fact]
    public void DirectLanChoiceRequiresAFreeVerifiedPortAndPreservesTheReviewedMac()
    {
        var request = new AdapterRequest(Guid.NewGuid(), Guid.NewGuid(), true) { NewLan = Port };
        var host = Host with { WiredUplinks = [Port], Networks = [] };
        var net = GuestDevices.NewNetwork(request, host);
        Assert.Equal(request.Network, net.Id);
        Assert.Equal("lan-ens160", net.Name);
        Assert.Equal(Port, net.Uplink);
        Assert.Equal(request.NewMac, (request with { NewLan = null }).NewMac);
        Assert.Throws<InvalidOperationException>(() => GuestDevices.NewNetwork(request, host with { WiredUplinks = [] }));
        Assert.Throws<InvalidOperationException>(() => GuestDevices.NewNetwork(request with { Add = false }, host));
        Assert.Throws<InvalidOperationException>(() => GuestDevices.NewNetwork(request, host with { Networks = [net with { Id = Guid.NewGuid(), Name = "existing" }] }));
        Assert.Throws<InvalidOperationException>(() => GuestDevices.NewNetwork(request, host with { Networks = [net with { Id = Guid.NewGuid(), Uplink = null }] }));
    }

    [Fact]
    public void OffersOnlyVerifiedPhysicalEthernetPorts()
    {
        Assert.Equal(Port, Assert.Single(NetworkPlanner.Uplinks(Ethernet, name => name == Port.Name)));
        Assert.Empty(NetworkPlanner.Uplinks(Ethernet, _ => false));
        foreach (var sample in new[]
        {
            "", null, "?", "{}", "[{}]", "[null]", Ethernet.Replace("LOWER_UP", "NO-CARRIER"),
            Ethernet.Replace("00:50", "01:50"), Ethernet.Replace("00:50", "invalid"),
            Ethernet.Replace("ether", "loopback"), Ethernet.Replace("ens160", "../etc"),
            Ethernet.Replace("{", "{\"master\":\"br0\","), Ethernet.Replace("{", "{\"linkinfo\":{\"info_kind\":\"veth\"},"),
            Ethernet.Replace("{", "{\"link\":\"ens192\","), Ethernet.Replace("\"operstate\":\"UP\"", "\"operstate\":\"DOWN\""),
            Ethernet[..^1] + "," + Ethernet[1..]
        }) Assert.Empty(NetworkPlanner.Uplinks(sample, _ => true));
    }

    [Fact]
    public void DefinitionNamesOneInterfaceAndUsesNoHostBridgeOrDhcp()
    {
        var id = Guid.NewGuid();
        var xml = NetworkPlanner.UplinkDefinition(Request, id);
        Assert.Null(xml.Element("bridge"));
        Assert.Null(xml.Element("ip"));
        Assert.Equal("bridge", (string?)xml.Element("forward")?.Attribute("mode"));
        Assert.Equal(Port.Name, (string?)xml.Element("forward")?.Attribute("dev"));
        Assert.Equal(Port.Name, (string?)Assert.Single(xml.Descendants("interface")).Attribute("dev"));
        Assert.Equal(Port, NetworkPlanner.ManagedUplink(xml, id));
        Assert.Null(NetworkPlanner.ManagedUplink(xml, Guid.NewGuid()));
        xml.SetAttributeValue("connections", 1);
        xml.Descendants("interface").Single().SetAttributeValue("connections", 1);
        Assert.Equal(Port, NetworkPlanner.ManagedUplink(xml, id));
        foreach (var change in new Action<XElement>[]
        {
            n => n.Element("metadata")!.Remove(),
            n => n.Element("forward")!.SetAttributeValue("mode", "passthrough"),
            n => n.Element("forward")!.SetAttributeValue("dev", "eth1"),
            n => n.Descendants("interface").Single().SetAttributeValue("dev", "eth1"),
            n => n.Element("forward")!.Add(new XElement("interface", new XAttribute("dev", "eth1"))),
            n => n.Add(new XElement("bridge", new XAttribute("name", "br0")))
        })
        {
            var copy = new XElement(xml);
            change(copy);
            Assert.Null(NetworkPlanner.ManagedUplink(copy, id));
        }
    }

    [Fact]
    public void RefusesAReplacementCardOrChangedNetwork()
    {
        var net = new NetworkInfo(Request.Name, "bridge", [], "", true) { Id = Guid.NewGuid(), Uplink = Port, Managed = true };
        var xml = NetworkPlanner.UplinkDefinition(Request, net.Id);
        NetworkPlanner.CheckUplink(xml, net, Host);
        foreach (var port in new[] { Port with { Name = "eno1" }, Port with { Mac = "02:02:01:10:20:30" } })
        {
            Assert.Throws<InvalidOperationException>(() =>
                NetworkPlanner.CheckUplink(xml, net, Host with { WiredUplinks = [port] }));
            Assert.Throws<InvalidOperationException>(() =>
                NetworkPlanner.CheckUplink(NetworkPlanner.UplinkDefinition(Request with { Uplink = port }, net.Id), net, Host));
        }
        Assert.Throws<InvalidOperationException>(() => NetworkPlanner.CheckUplink(xml, net with { Active = false }, Host));
        Assert.Throws<InvalidOperationException>(() => NetworkPlanner.CheckUplink(xml, net with { Uplink = null }, Host));
    }

    [Fact]
    public async Task RejectsStaleAndMixedRequestsBeforeMutation()
    {
        var planner = new NetworkPlanner(new MissingAdapter());
        foreach (var request in new[]
        {
            Request with { Uplink = Port with { Name = "enp1s0" } },
            Request with { Uplink = Port with { Mac = "00:11:22:33:44:55" } },
            Request with { InternalLan = true }, Request with { Bridge = "br0" }, Request with { PrivateRange = "192.168.22.0/24" },
            Request with { NatRange = "192.168.22.0/24" }, Request with { StartDefaultId = Guid.NewGuid() },
            Request
        }) await Assert.ThrowsAsync<InvalidOperationException>(() => planner.ExecuteAsync(request, Host, Guid.NewGuid(), default));
    }

    private sealed class MissingAdapter : ILinuxCommandRunner
    {
        public Task<LinuxCommandResult> RunAsync(LinuxCommandRequest request, bool dryRun, CancellationToken cancellationToken = default)
        {
            Assert.Equal("ip", request.FileName);
            Assert.Equal(["-j", "-d", "link", "show"], request.Arguments);
            return Task.FromResult(new LinuxCommandResult("ip", 0, "[]", "",
                DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, false));
        }
    }
}
