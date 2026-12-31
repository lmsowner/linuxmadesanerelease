// Copyright (c) 2026 LMS Developer. See LICENSE.md.
using System.Xml.Linq;
using LinuxMadeSane.Web.Services.Virtualisation;

namespace LinuxMadeSane.Tests.Security;

public sealed class VirtualDeviceTests
{
    [Fact]
    public void OnlyExpandsWithRoomForTheHost()
    {
        var host = VirtualOperationTests.Host;
        var vm = new GuestInfo(Guid.NewGuid(), "test", "shut off", "Ubuntu", 1, 1024, 16, 4, [], [], false, true);
        GuestDevices.Capacity(vm, host, 32);
        foreach (var bad in new[] { -1, 8, 16, 37, int.MaxValue })
            Assert.Throws<InvalidOperationException>(() => GuestDevices.Capacity(vm, host, bad));
    }

    [Fact]
    public void OnlyModifiesSimpleAdaptersAndNeverDuplicatesNetwork()
    {
        var net = new NetworkInfo("office", "bridge", [], "br0", true) { Id = Guid.NewGuid() };
        var xml = XElement.Parse("<domain><devices/></domain>");
        foreach (var bad in new[] { net with { Active = false }, net with { Mode = "route" } })
            Assert.Throws<InvalidOperationException>(() => GuestDevices.Device(xml, bad, true));
        var nic = GuestDevices.Device(xml, net, true);
        Assert.Equal("virtio", nic.Element("model")!.Attribute("type")!.Value);
        xml.Element("devices")!.Add(nic);
        Assert.Throws<InvalidOperationException>(() => GuestDevices.Device(xml, net, true));
        Assert.Throws<InvalidOperationException>(() => GuestDevices.Device(xml, net, false));
        nic.Add(new XElement("mac", new XAttribute("address", "52:54:00:12:34:56")));
        Assert.Same(nic, GuestDevices.Device(xml, net, false));
        nic.Add(new XElement("filterref", new XAttribute("filter", "locked")));
        Assert.Throws<InvalidOperationException>(() => GuestDevices.Device(xml, net, false));
        Assert.Throws<InvalidOperationException>(() => GuestDevices.Device(xml, net with { Name = "other" }, true));
    }
}
