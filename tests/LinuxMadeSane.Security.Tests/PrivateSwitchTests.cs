// Copyright (c) 2026 LMS Developer. See LICENSE.md.
using LinuxMadeSane.Web.Services.Virtualisation;
using System.Xml.Linq;

namespace LinuxMadeSane.Tests.Security;

public sealed class PrivateSwitchTests
{
    private static PrivateSwitch Lab => new(Guid.NewGuid(), "lab", "10.85.50");

    [Theory]
    [InlineData("10.0.0.255/24")]
    [InlineData("192.168.0.0/16")]
    [InlineData("172.32.0.0/24")]
    [InlineData("100.64.0.0/24")]
    [InlineData("169.254.169.0/24")]
    [InlineData("2001:db8::/24")]
    [InlineData("10.0.0.0/24 ")]
    public void RejectsUnsafeSubnets(string value) =>
        Assert.Throws<InvalidOperationException>(() => PrivateSwitch.Subnet(value));

    [Fact]
    public void ReservationsAndSourcePolicyAreBoundToOneNetwork()
    {
        var lab = Lab;
        var net = new NetworkInfo("lab", "No forwarding", ["10.85.50.1/24"], lab.Bridge, true) { Id = lab.Id };
        Assert.Equal(lab, PrivateSwitch.From(net));
        Assert.Equal("10.85.50", PrivateSwitch.Subnet("10.85.50.0/24"));
        var reservations = lab.Network().Descendants("host").ToArray();
        Assert.Equal(32, reservations.Select(h => h.Attribute("mac")!.Value).Distinct().Count());
        foreach (var n in Enumerable.Range(2,32))
        {
            var device = lab.Adapter(n);
            Assert.True(lab.Valid(device));
            Assert.False(Lab.Valid(device));
            device.Descendants("parameter").Single().SetAttributeValue("value", "10.85.50.1");
            Assert.False(lab.Valid(device));
        }
        Assert.Throws<InvalidOperationException>(() => lab.Adapter(0));
        Assert.Throws<InvalidOperationException>(() => lab.Adapter(34));
        var xml = new XElement("domain", new XElement("devices", lab.Adapter(2)));
        Assert.Throws<InvalidOperationException>(() => GuestDevices.Device(xml, net with { Mode="nat" }, true));
    }

    [Fact]
    public void ExistingAdapterRetainsItsOwnReservationAcrossMoves()
    {
        var lab = Lab;
        var network = lab.Network();
        const string mac = "52:54:00:12:34:56";
        Assert.Equal(2, lab.Slot(network, mac));
        network.Descendants("host").First().SetAttributeValue("mac", mac);
        Assert.True(lab.Matches(network, lab.Rules()));
        Assert.Equal(2, lab.Slot(network, mac));
        Assert.Equal(3, lab.Slot(network, "52:54:00:12:34:57"));
        network.Descendants("host").Last().SetAttributeValue("mac", mac);
        Assert.False(lab.Matches(network, lab.Rules()));
        Assert.Throws<InvalidOperationException>(() => lab.Slot(network, "00:00:00:00:00:00"));
    }

    [Fact]
    public void DriftOrMissingDefaultDenyFailsVerification()
    {
        var lab = Lab;
        var net = lab.Network();
        var filter = lab.Rules();
        Assert.Null(net.Element("forward"));
        Assert.Null(net.Descendants("range").FirstOrDefault());
        Assert.Equal("no", (string?)net.Element("dns")?.Attribute("enable"));
        net.SetAttributeValue("connections", "2");
        Assert.True(lab.Matches(net, filter));
        var last = filter.Elements("rule").Last();
        Assert.Equal("inout", (string?)last.Attribute("direction"));
        Assert.Equal("drop", (string?)last.Attribute("action"));
        last.Remove();
        Assert.False(lab.Matches(net, filter));
        net.Add(new XElement("forward", new XAttribute("mode", "nat")));
        Assert.False(lab.Matches(net, lab.Rules()));
    }
}
