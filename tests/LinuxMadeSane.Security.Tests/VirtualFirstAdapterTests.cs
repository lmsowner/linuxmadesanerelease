// Copyright (c) 2026 LMS Developer. See LICENSE.md.
using System.Text;
using System.Xml.Linq;
using LinuxMadeSane.Core.Abstractions;
using LinuxMadeSane.Core.Models.RdpOptimizer;
using LinuxMadeSane.Web.Services.Virtualisation;

namespace LinuxMadeSane.Tests.Security;

public sealed class VirtualFirstAdapterTests
{
    private sealed class Guest(string mode = "nat", string state = "running") : ILinuxCommandRunner
    {
        internal readonly GuestInfo Vm = new(Guid.NewGuid(), "vm", state, "Arch", 1, 1024, 16, 1, [], [], false, true);
        internal readonly PrivateSwitch Segment = new(Guid.NewGuid(), "lab", "192.168.120");
        internal NetworkInfo Network => mode == "private"
            ? new("lab", "No forwarding", [Segment.Address(1) + "/24"], Segment.Bridge, true) { Id = Segment.Id }
            : new("lab", mode, [], "br0", true) { Id = Segment.Id };
        internal HostInventory Host => VirtualOperationTests.Host with { Guests = [Vm], Networks = [Network] };
        internal AdapterRequest Request => new(Vm.Id, Segment.Id, true);
        internal XElement? Saved, Live, PrivateNet;
        internal bool Running => Vm.State == "running";
        internal bool Active = true, FailAfterConfig, Unrelated, FailRollback;
        internal int Attaches, Detaches;
        public Task<LinuxCommandResult> RunAsync(LinuxCommandRequest request, bool dryRun, CancellationToken token = default)
        {
            Assert.Equal("virsh", request.FileName);
            Assert.True(request.RequiresSudo);
            Assert.False(dryRun);
            var args = request.Arguments;
            Assert.Equal(["--connect", "qemu:///system"], args.Take(2));
            int status = 0;
            string output = "";
            switch (args[2])
            {
                case "list":
                    Assert.Contains(Running ? "--state-running" : "--state-shutoff", args);
                    output = Vm.Id.ToString();
                    break;
                case "net-list": output = Active ? Segment.Id.ToString() : ""; break;
                case "net-dumpxml":
                    output = mode == "private" ? (PrivateNet ??= Segment.Network()).ToString() :
                        $"<network><uuid>{Segment.Id}</uuid><name>lab</name><bridge name='br0'/><forward mode='{mode}'/></network>";
                    break;
                case "nwfilter-dumpxml": output = Segment.Rules().ToString(); break;
                case "net-update":
                    Assert.Equal("modify", args[4]);
                    PrivateNet!.Descendants("host").First().ReplaceWith(XElement.Parse(args[6]));
                    break;
                case "dumpxml":
                    bool live = !args.Contains("--inactive");
                    output = $"""
                        <domain {(live ? "id='3'" : "")}><name>vm</name><uuid>{Vm.Id}</uuid>
                        <metadata><managed xmlns='urn:linuxmadesane:virtualisation:1'/></metadata>
                        <devices>{(live ? Live : Saved)}</devices></domain>
                        """;
                    break;
                case "attach-device":
                    Attaches++;
                    Assert.Contains("--config", args);
                    Assert.Equal(Running, args.Contains("--live"));
                    Saved = XElement.Parse(Encoding.UTF8.GetString(request.StandardInputBytes!));
                    if (FailAfterConfig) status = 1;
                    else if (Unrelated) Live = XElement.Parse("<interface type='user'/>");
                    else if (Running) Live = new XElement(Saved);
                    break;
                case "detach-device":
                    Detaches++;
                    Assert.Equal("--config", args.Last());
                    if (FailRollback) status = 1;
                    else Saved = null;
                    break;
                default: throw new NotSupportedException(args[2]);
            }
            return Task.FromResult(new LinuxCommandResult("virsh", status, output, "", default, default, false));
        }
    }

    [Theory]
    [InlineData("nat")]
    [InlineData("bridge")]
    public async Task FirstAdapterIsReviewedAndVerifiedLiveAndOnDisk(string mode)
    {
        var guest = new Guest(mode);
        var svc = new GuestDevices(guest);
        var request = guest.Request;
        var review = await svc.ReviewAsync(request, guest.Host, default);
        Assert.Equal(review, await svc.ReviewAsync(request, guest.Host, default));
        Assert.Contains(request.NewMac, review);
        Assert.Equal(0, guest.Attaches);
        await svc.ExecuteAsync(request, guest.Host, default);
        Assert.True(XNode.DeepEquals(guest.Saved, guest.Live));
        Assert.Equal(request.NewMac, (string?)guest.Live!.Element("mac")!.Attribute("address"));
        Assert.Equal("lab", (string?)guest.Live.Element("source")!.Attribute("network"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => svc.ExecuteAsync(request, guest.Host, default));
        Assert.Equal(1, guest.Attaches);
    }

    [Fact]
    public void MovingSecondCardTargetsItsSavedMacAndRejectsStaleOrAmbiguousChoices()
    {
        var fixture = new Guest(state: "shut off");
        const string lan = "52:54:00:00:01:aa", wan = "52:54:00:00:01:bb";
        var vm = fixture.Vm with
        {
            Networks = ["lan", "wan"],
            Adapters = [new("lan", "virtio", lan, false), new("wan", "virtio", wan, false)]
        };
        var request = new AdapterRequest(vm.Id, Guid.NewGuid(), true, true, wan);
        var domain = XElement.Parse($"""
            <domain><devices>
              <interface type="network"><source network="lan"/><mac address="{lan}"/></interface>
              <interface type="network"><source network="wan"/><mac address="{wan}"/></interface>
            </devices></domain>
            """);
        Assert.Equal("wan", (string?)GuestDevices.SelectedAdapter(domain, vm, request).Element("source")?.Attribute("network"));
        Assert.Throws<InvalidOperationException>(() => GuestDevices.SelectedAdapter(domain, vm, request with { ExistingMac = null }));
        Assert.Throws<InvalidOperationException>(() => GuestDevices.SelectedAdapter(domain, vm, request with { Guest = Guid.NewGuid() }));
        domain.Descendants("source").Last().SetAttributeValue("network", "other");
        Assert.Throws<InvalidOperationException>(() => GuestDevices.SelectedAdapter(domain, vm, request));
        domain.Descendants("mac").First().SetAttributeValue("address", wan);
        Assert.Throws<InvalidOperationException>(() => GuestDevices.SelectedAdapter(domain, vm, request));
    }

    [Fact]
    public async Task RejectChangedNetworksExistingDevicesAndIneligibleMachines()
    {
        var guest = new Guest();
        var svc = new GuestDevices(guest);
        var host = guest.Host;
        var request = guest.Request;
        async Task Reject(HostInventory h) =>
            await Assert.ThrowsAsync<InvalidOperationException>(() => svc.ExecuteAsync(request, h, default));
        await Reject(host with { GuestInventoryComplete = false });
        await Reject(host with { Guests = [guest.Vm with { Managed = false }] });
        await Reject(host with { Networks = [guest.Network with { Bridge = "other" }] });
        guest.Saved = new XElement("interface");
        await Reject(host);
        guest.Live = guest.Saved;
        guest.Saved = null;
        await Reject(host);
        guest.Live = null;
        guest.Active = false;
        await Reject(host);
        Assert.Equal(0, guest.Attaches);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task PartialAttachRevertsOnlyOurAdapterAndReportsUncertainty(bool unrelated, bool failRollback)
    {
        var guest = new Guest { FailAfterConfig = !unrelated, Unrelated = unrelated, FailRollback = failRollback };
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            new GuestDevices(guest).ExecuteAsync(guest.Request, guest.Host, default));
        Assert.Equal(1, guest.Detaches);
        Assert.Equal(failRollback, guest.Saved != null);
        Assert.Equal(unrelated, guest.Live != null);
        Assert.Equal(unrelated || failRollback, ex.Message.Contains("rollback"));
    }

    [Fact]
    public async Task PrivateFirstAdapterRequiresStoppedGuestAndVerifiedFilterAndReservation()
    {
        var running = new Guest("private");
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            new GuestDevices(running).ExecuteAsync(running.Request, running.Host, default));
        Assert.Equal(0, running.Attaches);
        var guest = new Guest("private", "shut off");
        var req = guest.Request;
        var svc = new GuestDevices(guest);
        Assert.Contains(guest.Segment.Address(2), await svc.ReviewAsync(req, guest.Host, default));
        await svc.ExecuteAsync(req, guest.Host, default);
        Assert.True(guest.Segment.Valid(guest.Saved!));
        Assert.Equal(req.NewMac, (string?)guest.PrivateNet!.Descendants("host").First().Attribute("mac"));
        Assert.Null(guest.Live);
    }
}
