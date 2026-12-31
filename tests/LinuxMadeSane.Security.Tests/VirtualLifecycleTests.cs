// Copyright (c) 2026 LMS Developer. See LICENSE.md.
using System.Xml.Linq;
using LinuxMadeSane.Core.Abstractions;
using LinuxMadeSane.Core.Models.RdpOptimizer;
using LinuxMadeSane.Web.Services.Virtualisation;

namespace LinuxMadeSane.Tests.Security;

public sealed class VirtualLifecycleTests
{
    private static GuestInfo Machine => new(Guid.NewGuid(), "safe", "shut off", "Ubuntu", 2, 1536,
        16, 3, [], [], false, true);

    [Fact]
    public void ForceStopCannotTargetAnEarlierBoot()
    {
        var guest = Machine with { State = "running", Instance = 23 };
        var host = VirtualOperationTests.Host with { Guests = [guest] };
        var request = new GuestRequest(guest.Id, GuestAction.ForceStop) { Instance = 23 };
        Assert.Equal(guest, GuestLifecycle.Target(request, host));
        Assert.Throws<InvalidOperationException>(() => GuestLifecycle.Target(request with { Instance = 22 }, host));
        Assert.Throws<InvalidOperationException>(() => GuestLifecycle.Target(request, host with { Guests = [guest with { State = "shut off" }] }));
        Assert.True(GuestLifecycle.StartedWithMenu(XElement.Parse("<domain><os><bootmenu enable='yes' timeout='10000'/></os></domain>")));
        Assert.False(GuestLifecycle.StartedWithMenu(XElement.Parse("<domain><os><bootmenu enable='yes' timeout='5000'/></os></domain>")));
    }

    [Fact]
    public async Task ShutdownNeedsProofAndNeverEscalates()
    {
        await GuestLifecycle.WaitForShutdown(() => Task.FromResult(true), default);
        var error = await Assert.ThrowsAsync<ShutdownPendingException>(() =>
            GuestLifecycle.WaitForShutdown(() => Task.FromResult(false), default, 0));
        Assert.Contains("Force stop", error.Message);
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            GuestLifecycle.WaitForShutdown(() => Task.FromResult(false), cancelled.Token));
    }

    [Fact]
    public void SwitchingFirmwareRequiresAnOfflineMatchingGuestAndKeepsTheDisk()
    {
        var vm = Machine;
        var host = VirtualOperationTests.Host with { Architecture = "x86_64", Guests = [vm] };
        var request = new GuestRequest(vm.Id, GuestAction.ToUefi);
        Assert.Equal(vm, GuestLifecycle.Target(request, host));
        Assert.Throws<InvalidOperationException>(() => GuestLifecycle.Target(request with { Action = GuestAction.ToBios }, host));
        Assert.Throws<InvalidOperationException>(() => GuestLifecycle.Target(request, host with { Guests = [vm with { State = "running" }] }));
        var xml = XElement.Parse("<domain><name>safe</name><os><type arch='x86_64' machine='pc-q35-10.1'>hvm</type><boot dev='hd'/></os><devices><disk device='disk'/></devices></domain>");
        var efi = GuestLifecycle.ChangeFirmware(xml, GuestAction.ToUefi);
        var os = efi.Element("os")!;
        Assert.Equal("efi", (string?)os.Attribute("firmware"));
        Assert.Null(xml.Element("os")!.Attribute("firmware"));
        os.Add(XElement.Parse("<loader type='pflash'/>"), new XElement("nvram", "/var/lib/libvirt/qemu/nvram/safe_VARS.fd"));
        Assert.True(XNode.DeepEquals(xml, GuestLifecycle.ChangeFirmware(efi, GuestAction.ToBios)));
        os.Element("nvram")!.Value = "/other.fd";
        Assert.Throws<InvalidOperationException>(() => GuestLifecycle.ChangeFirmware(efi, GuestAction.ToBios));
        xml.Element("devices")!.Add(new XElement("tpm"));
        Assert.Throws<InvalidOperationException>(() => GuestLifecycle.ChangeFirmware(xml, GuestAction.ToUefi));
    }

    [Fact]
    public void FirmwareBootPreservesSavedBootOrderAndFirmware()
    {
        var vm = Machine;
        var host = VirtualOperationTests.Host with { Guests = [vm], Architecture = "x86_64" };
        var request = new GuestRequest(vm.Id, GuestAction.Firmware);
        Assert.Equal(vm, GuestLifecycle.Target(request, host));
        Assert.Throws<InvalidOperationException>(() => GuestLifecycle.Target(request, host with { Architecture = "aarch64" }));
        Assert.Throws<InvalidOperationException>(() => GuestLifecycle.Target(request, host with { AvailableMiB = 100 }));
        var saved = XElement.Parse("<domain><os firmware='efi'><type arch='x86_64'>hvm</type><boot dev='hd'/><bootmenu enable='no'/><nvram>vars.fd</nvram></os><devices><graphics type='vnc'/></devices></domain>");
        var live = GuestLifecycle.FirmwareDefinition(saved);
        Assert.Equal("no", (string?)saved.Descendants("bootmenu").Single().Attribute("enable"));
        Assert.Equal("yes", (string?)live.Descendants("bootmenu").Single().Attribute("enable"));
        live.Descendants("bootmenu").Remove();
        saved.Descendants("bootmenu").Remove();
        Assert.True(XNode.DeepEquals(saved, live));
        saved.Descendants("graphics").Remove();
        Assert.Throws<InvalidOperationException>(() => GuestLifecycle.FirmwareDefinition(saved));
    }

    [Fact]
    public void ExplicitPowerAndAutostartHaveNoSecondPrompt()
    {
        var immediate = Enum.GetValues<GuestAction>()
            .Where(LinuxMadeSane.Web.Components.Pages.Virtualisation.RunsImmediately).ToArray();
        Assert.Equal([GuestAction.Start, GuestAction.Shutdown, GuestAction.Restart, GuestAction.ForceStop, GuestAction.Enable, GuestAction.Disable, GuestAction.Firmware], immediate);
    }

    [Fact]
    public void ResetRequiresARunningManagedGuest()
    {
        var vm = Machine;
        var reset = new GuestRequest(vm.Id, GuestAction.Reset);
        foreach (var state in new[] { "paused", "shut off", "shutting down", "unknown" })
            Assert.Throws<InvalidOperationException>(() => GuestLifecycle.Target(reset,
                VirtualOperationTests.Host with { Guests = [vm with { State = state }] }));
        var running = vm with { State = "running" };
        Assert.Equal(running, GuestLifecycle.Target(reset, VirtualOperationTests.Host with { Guests = [running] }));
    }

    [Fact]
    public void NoMutationTargetsUnmanagedGuests()
    {
        var vm = Machine with { Managed = false };
        var host = VirtualOperationTests.Host with { Architecture = "x86_64", Guests = [vm] };
        foreach (var action in Enum.GetValues<GuestAction>())
            Assert.Throws<InvalidOperationException>(() => GuestLifecycle.Target(new(vm.Id, action, 2, 2048), host));
    }

    [Theory]
    [InlineData(GuestAction.Resize)]
    [InlineData(GuestAction.Eject)]
    [InlineData(GuestAction.Start)]
    [InlineData(GuestAction.Firmware)]
    [InlineData(GuestAction.Resume)]
    public void RunningGuestBlocksUnsafeChanges(GuestAction action)
    {
        var vm = Machine with { State = "running" };
        var host = VirtualOperationTests.Host with { Architecture = "x86_64", Guests = [vm] };
        Assert.Throws<InvalidOperationException>(() => GuestLifecycle.Target(new(vm.Id, action, 2, 2048), host));
    }

    [Fact]
    public void PreservesHostCapacityAndOriginalDefinition()
    {
        var vm = Machine;
        var host = VirtualOperationTests.Host with { Guests = [vm] };
        var change = new GuestRequest(vm.Id, GuestAction.Resize, 2, 2048);
        Assert.Equal(vm, GuestLifecycle.Target(change, host));
        Assert.Throws<InvalidOperationException>(() => GuestLifecycle.Target(change with { Cpus = 32 }, host));
        Assert.Throws<InvalidOperationException>(() => GuestLifecycle.Target(change with { MemoryMiB = 6000 }, host));
        Assert.Throws<InvalidOperationException>(() => GuestLifecycle.Target(change with { Action = GuestAction.Start }, host with { AvailableMiB = 2000 }));
        var old = XElement.Parse("<domain><memory>1024</memory><vcpu>1</vcpu><devices><disk device='disk'><source file='system'/></disk><disk device='cdrom'><source file='iso'/></disk></devices></domain>");
        var edited = GuestLifecycle.Edit(old, change);
        Assert.Equal("1", old.Element("vcpu")!.Value);
        Assert.Equal("2", edited.Element("vcpu")!.Value);
        Assert.Equal("2097152", edited.Element("memory")!.Value);
        Assert.Equal(2, edited.Descendants("source").Count());
        Assert.Throws<InvalidOperationException>(() => GuestLifecycle.Edit(edited, change with { Action = GuestAction.Eject }));
    }

    [Fact]
    public void OnlyAcceptOneReadOnlyFileTray()
    {
        const string drive = "<disk device='cdrom' type='file'><source file='/a.iso'/><target dev='sda'/><readonly/></disk>";
        static GuestMedia? Read(string disks) => GuestMedia.Read(XElement.Parse($"<domain><devices>{disks}</devices></domain>"));
        Assert.Equal(new GuestMedia("sda", "/a.iso"), Read(drive));
        Assert.Equal(new GuestMedia("sda", null), Read(drive.Replace("file='/a.iso'", "index='3'")));
        Assert.Null(Read(drive + drive));
        Assert.Null(Read(drive + "<disk device='disk'><target dev='sda'/></disk>"));
        Assert.Null(Read(drive.Replace("cdrom", "disk")));
        Assert.Null(Read(drive.Replace("sda", "--force")));
        Assert.Null(Read(drive.Replace("<readonly/>", "")));
        Assert.Null(Read(drive.Replace("file='/a.iso'", "dev='/dev/sda'")));
    }

    [Theory]
    [InlineData("running", true, "--live --config")]
    [InlineData("running", false, "--config")]
    [InlineData("shut off", false, "--config")]
    public async Task EjectKeepsEmptyDriveAcrossBoots(string state, bool mounted, string expected)
    {
        var vm = Machine with { State = state, Media = new("sda", "/a.iso") };
        var runner = new Tray(vm) { Live = mounted ? "/a.iso" : null };
        var host = VirtualOperationTests.Host with { Guests = [vm] };
        var request = new GuestRequest(vm.Id, GuestAction.Eject) { Media = vm.Media };
        await new GuestLifecycle(runner).ExecuteAsync(request, host, default);
        Assert.Equal(expected, string.Join(" ", runner.Changes));
        Assert.Null(runner.Saved);
        Assert.Null(runner.Live);
    }

    [Theory]
    [InlineData("/a.iso", "/a.iso", true)]
    [InlineData("/other.iso", "/a.iso", false)]
    [InlineData("/a.iso", "/other.iso", false)]
    public async Task ChangedOrLockedDiscNeverChangesNextBoot(string live, string saved, bool locked)
    {
        var vm = Machine with { State = "running", Media = new("sda", "/a.iso") };
        var runner = new Tray(vm) { Live = live, Saved = saved, Locked = locked };
        var host = VirtualOperationTests.Host with { Guests = [vm] };
        var request = new GuestRequest(vm.Id, GuestAction.Eject) { Media = vm.Media };
        await Assert.ThrowsAsync<InvalidOperationException>(() => new GuestLifecycle(runner).ExecuteAsync(request, host, default));
        Assert.Equal(locked ? "--live" : "", string.Join(" ", runner.Changes));
        Assert.Equal(saved, runner.Saved);
        Assert.Equal(live, runner.Live);
    }

    private static readonly ProvisionImage Iso = new("local", "Test", "test.iso", new string('1', 64),
        "aarch64", "iso", Format: "raw") { LocalBytes = 2048 };

    [Theory]
    [InlineData("running", "--live --config")]
    [InlineData("shut off", "--config")]
    public async Task InsertChecksTheLiveAndSavedTray(string state, string expected)
    {
        var vm = Machine with { State = state, Media = new("sda", null) };
        var runner = new Tray(vm) { Saved = null };
        var request = new InsertIso(vm.Id, Iso, vm.Media);
        var host = VirtualOperationTests.Host with { Guests = [vm] };
        await request.MountAsync(new VirtualCommand(runner, default), request.Target(host));
        Assert.Equal(expected, string.Join(" ", runner.Changes));
        Assert.Equal(Iso.Source, runner.Saved);
        Assert.Equal(state == "running" ? Iso.Source : null, runner.Live);
    }

    [Theory]
    [InlineData(null, "/changed.iso", false)]
    [InlineData("/changed.iso", null, false)]
    [InlineData(null, null, true)]
    public async Task InsertNeverReplacesAnotherDiscOrForcesALockedTray(string? live, string? saved, bool locked)
    {
        var vm = Machine with { State = "running", Media = new("sda", null) };
        var runner = new Tray(vm) { Live = live, Saved = saved, Locked = locked };
        var request = new InsertIso(vm.Id, Iso, vm.Media);
        await Assert.ThrowsAsync<InvalidOperationException>(() => request.MountAsync(new VirtualCommand(runner, default), vm));
        Assert.Equal(locked ? "--live" : "", string.Join(" ", runner.Changes));
        Assert.Equal(live, runner.Live);
        Assert.Equal(saved, runner.Saved);
    }

    [Fact]
    public void InsertRequiresCompatibleLocalIsoAndManagedGuest()
    {
        var vm = Machine with { Media = new("sda", null) };
        var host = VirtualOperationTests.Host with { Guests = [vm] };
        var request = new InsertIso(vm.Id, Iso, vm.Media);
        foreach (var image in new[] { Iso with { Architecture = "x86_64" }, Iso with { LocalBytes = null },
            Iso with { LocalBytes = 0 }, Iso with { Kind = "disk" }, Iso with { Kind = "cloud" } })
            Assert.Throws<InvalidOperationException>(() => (request with { Image = image }).Target(host));
        foreach (var changed in new[] { vm with { Managed = false }, vm with { State = "paused" },
            vm with { Media = new("sda", "/other.iso") }, vm with { Media = null } })
            Assert.Throws<InvalidOperationException>(() => request.Target(host with { Guests = [changed] }));
        var noDrive = request with { Tray = null };
        Assert.Throws<InvalidOperationException>(() => noDrive.CheckDrive(
            XElement.Parse("<domain><devices><disk device='disk'><target dev='sda'/></disk></devices></domain>")));
    }

    private sealed class Tray(GuestInfo vm) : ILinuxCommandRunner
    {
        public string? Saved { get; set; } = "/a.iso";
        public string? Live { get; set; }
        public bool Locked { get; init; }
        public List<string> Changes { get; } = [];

        public Task<LinuxCommandResult> RunAsync(LinuxCommandRequest request, bool dryRun, CancellationToken cancellationToken = default)
        {
            Assert.False(dryRun);
            Assert.Equal("virsh", request.FileName);
            var id = vm.Id.ToString();
            var args = request.Arguments.Skip(2).ToArray();
            var status = 0;
            var output = "";
            if (args[0] == "dumpxml")
            {
                var file = args.Contains("--inactive") ? Saved : Live;
                var source = file == null ? "<source index='3'/>" : $"<source file='{file}'/>";
                output = $"<domain><name>safe</name><uuid>{id}</uuid><metadata><managed xmlns='urn:linuxmadesane:virtualisation:1'/></metadata>" +
                    $"<devices><disk type='file' device='cdrom'>{source}<target dev='sda'/><readonly/></disk></devices></domain>";
            }
            else if (args is ["list", "--all", "--state-shutoff", "--uuid"]) output = id;
            else if (args is ["list", "--all", "--persistent", "--without-managed-save", var filter, "--uuid"])
            {
                Assert.Equal(vm.State == "running" ? "--state-running" : "--state-shutoff", filter);
                output = id;
            }
            else if (args.Contains("--insert"))
            {
                Assert.Equal(new[] { "change-media", id, "sda", Iso.Source, "--insert", args[^1] }, args);
                Changes.Add(args[^1]);
                if (args[^1] == "--config") Saved = Iso.Source;
                else if (Locked) status = 1;
                else Live = Iso.Source;
            }
            else
            {
                Assert.Equal(new[] { "change-media", id, "sda", "--eject", args[^1] }, args);
                Changes.Add(args[^1]);
                if (args[^1] == "--config") Saved = null;
                else if (Locked) status = 1;
                else Live = null;
            }
            return Task.FromResult(new LinuxCommandResult("virsh", status, output, "", DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, false));
        }
    }
}
