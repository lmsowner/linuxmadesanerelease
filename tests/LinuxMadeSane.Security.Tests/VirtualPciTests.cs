// Copyright (c) 2026 LMS Developer. See LICENSE.md.
using System.Text;
using System.Xml.Linq;
using LinuxMadeSane.Core.Abstractions;
using LinuxMadeSane.Core.Models.RdpOptimizer;
using LinuxMadeSane.Web.Services.Virtualisation;

namespace LinuxMadeSane.Tests.Security;

public sealed class VirtualPciTests
{
    private sealed class Fixture : ILinuxCommandRunner, IDisposable
    {
        internal const string Address = "0000:09:00.0";
        internal readonly string Root = Directory.CreateTempSubdirectory().FullName;
        internal string Card => Root + "/sys/bus/pci/devices/" + Address;
        internal readonly GuestInfo Vm = new(Guid.NewGuid(), "guest", "shut off", "Linux", 1, 1024, 16, 1, [], [], false, true);
        internal GuestInfo Other => Vm with { Id = OtherId, Name = "external", Managed = false, State = "running" };
        private static readonly Guid OtherId = Guid.NewGuid();
        internal HostInventory Host => VirtualOperationTests.Host with { Guests = [Vm, Other] };
        internal GuestPci Service => new(this) { Root = Root };
        internal PciRequest Request => new(Vm.Id, new(Address, "0300001234abcd00000000"), true);
        internal XElement? Saved, OtherSaved, OtherLive;
        internal bool Stale, IgnoreWrite, Filtered, Started;
        internal int Writes;
        internal void Put(string name, string value)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(name)!);
            File.WriteAllText(name, value + "\n");
        }

        internal Fixture()
        {
            var driver = Root + "/sys/bus/pci/drivers/vfio-pci";
            Directory.CreateDirectory(driver);
            Directory.CreateDirectory(Card + "/iommu_group/devices/" + Address);
            Directory.CreateSymbolicLink(driver + "/" + Address, Card);
            Directory.CreateSymbolicLink(Card + "/driver", driver);
            Put(Root + "/proc/cmdline", "intel_iommu=on");
            Put(Root + "/sys/module/vfio/parameters/enable_unsafe_noiommu_mode", "N");
            Put(Root + "/sys/module/vfio_iommu_type1/parameters/allow_unsafe_interrupts", "N");
            Put(Card + "/reset", "");
            Put(Card + "/class", "0x030000");
            Put(Card + "/vendor", "0x1234");
            Put(Card + "/device", "0xabcd");
            Put(Card + "/subsystem_vendor", "0x0000");
            Put(Card + "/subsystem_device", "0x0000");
        }

        public Task<LinuxCommandResult> RunAsync(LinuxCommandRequest request, bool dryRun, CancellationToken token = default)
        {
            var args = request.Arguments;
            Assert.Equal("virsh", request.FileName);
            Assert.Equal(["--connect", "qemu:///system"], args.Take(2));
            Assert.True(request.RequiresSudo);
            string output = "";
            switch (args[2])
            {
                case "list":
                    output = args.Contains("--state-shutoff") ? Started ? "" : Vm.Id.ToString()
                        : Stale ? Vm.Id.ToString() : $"{Vm.Id}\n{Other.Id}";
                    break;
                case "dumpxml":
                    var vm = args[3] == Vm.Id.ToString() ? Vm : Other;
                    bool live = !args.Contains("--inactive");
                    output = $"""
                        <domain {(live ? "id='7'" : "")}><uuid>{vm.Id}</uuid><name>{vm.Name}</name>
                        <metadata><managed xmlns="urn:linuxmadesane:virtualisation:1"/></metadata>
                        <devices>{(vm.Managed ? Saved : live ? OtherLive : OtherSaved)}
                        {(Filtered ? "<interface><filterref/></interface>" : "")}</devices></domain>
                        """;
                    break;
                case "attach-device": case "detach-device":
                    Assert.Equal([Vm.Id.ToString(), "/dev/stdin", "--config"], args.Skip(3));
                    var device = XElement.Parse(Encoding.UTF8.GetString(request.StandardInputBytes!));
                    Assert.Equal("no", (string?)device.Attribute("managed"));
                    Assert.Equal("pci", (string?)device.Attribute("type"));
                    Assert.Equal("0x09", (string?)device.Element("source")!.Element("address")!.Attribute("bus"));
                    Writes++;
                    if (!IgnoreWrite) Saved = args[2] == "attach-device" ? device : null;
                    break;
                default: throw new NotSupportedException(args[2]);
            }
            return Task.FromResult(new LinuxCommandResult("virsh", 0, output, "", default, default, false));
        }
        public void Dispose() => Directory.Delete(Root, true);
    }

    [Fact]
    public async Task DedicatedDeviceCanBeReservedAndReleasedEvenAfterUnplug()
    {
        using var f = new Fixture();
        var summary = await f.Service.ReviewAsync(f.Request, f.Host, default);
        Assert.Contains("Graphics card 1234:abcd", summary);
        Assert.Equal(0, f.Writes);
        await f.Service.ApplyAsync(f.Request, f.Host, default);
        await GuestPci.CheckStartAsync(new(f, default), f.Vm, f.Host, f.Root);
        await Assert.ThrowsAsync<InvalidOperationException>(() => f.Service.ApplyAsync(f.Request, f.Host, default));
        f.Put(f.Card + "/device", "0x3456");
        await Assert.ThrowsAsync<InvalidOperationException>(() => GuestPci.CheckStartAsync(new(f, default), f.Vm, f.Host, f.Root));
        File.Delete(f.Card + "/reset");
        await f.Service.ApplyAsync(f.Request with { Attach = false }, f.Host, default);
        Assert.Null(f.Saved);
        Assert.Equal(2, f.Writes);
    }

    [Theory]
    [InlineData("group")]
    [InlineData("function")]
    [InlineData("boot")]
    [InlineData("storage")]
    [InlineData("interrupts")]
    [InlineData("iommu")]
    [InlineData("acs")]
    [InlineData("active")]
    [InlineData("stale")]
    [InlineData("filtered")]
    [InlineData("identity")]
    [InlineData("external")]
    [InlineData("live")]
    public async Task AssignmentRechecksIsolationAndOwnership(string unsafeState)
    {
        using var f = new Fixture();
        await f.Service.ReviewAsync(f.Request, f.Host, default);
        XElement used = XElement.Parse("<hostdev type='pci'><source><address domain='0x0000' bus='0x09' slot='0x00' function='0x0'/></source></hostdev>");
        switch (unsafeState)
        {
            case "group": Directory.CreateDirectory(f.Card + "/iommu_group/devices/0000:10:00.0"); break;
            case "function": Directory.CreateDirectory(f.Card[..^1] + "1"); break;
            case "boot": f.Put(f.Card + "/boot_vga", "1"); break;
            case "storage": f.Put(f.Card + "/class", "0x010000"); break;
            case "interrupts": f.Put(f.Root + "/sys/module/vfio_iommu_type1/parameters/allow_unsafe_interrupts", "Y"); break;
            case "iommu": f.Put(f.Root + "/sys/module/vfio/parameters/enable_unsafe_noiommu_mode", "Y"); break;
            case "acs": f.Put(f.Root + "/proc/cmdline", "pcie_acs_override=downstream"); break;
            case "active": f.Started = true; break;
            case "stale": f.Stale = true; break;
            case "filtered": f.Filtered = true; break;
            case "identity": f.Put(f.Card + "/vendor", "0x0001"); break;
            case "external": f.OtherSaved = used; break;
            case "live": f.OtherLive = used; break;
        }
        await Assert.ThrowsAsync<InvalidOperationException>(() => f.Service.ApplyAsync(f.Request, f.Host, default));
        Assert.Equal(0, f.Writes);
    }

    [Fact]
    public async Task UnknownInputsAndUnverifiedWritesAreRejected()
    {
        using var f = new Fixture();
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            f.Service.ApplyAsync(f.Request with { Card = new("../host", "unexpected") }, f.Host, default));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            f.Service.ApplyAsync(f.Request, f.Host with { GuestInventoryComplete = false }, default));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            f.Service.ApplyAsync(f.Request with { Guest = f.Other.Id }, f.Host, default));
        Assert.Equal(0, f.Writes);
        f.IgnoreWrite = true;
        await Assert.ThrowsAsync<InvalidOperationException>(() => f.Service.ApplyAsync(f.Request, f.Host, default));
        Assert.Equal(1, f.Writes);
    }
}
