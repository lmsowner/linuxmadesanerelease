// Copyright (c) 2026 LMS Developer. See LICENSE.md.
using LinuxMadeSane.Web.Services.Virtualisation;

namespace LinuxMadeSane.Tests.Security;

public sealed class VirtualDiskTests
{
    private static readonly GuestInfo Vm = new(Guid.NewGuid(), "one", "shut off", "Linux", 1, 1024, 32, 2, [], [], false, true);
    private static readonly HostInventory Host = VirtualOperationTests.Host with { Guests = [Vm] };
    private static readonly VmDisk Disk = new("a", "Data", 2, 1, Vm.Id, "vdb", null, "stamp");

    [Theory]
    [InlineData(DiskAction.Attach)]
    [InlineData(DiskAction.Detach)]
    [InlineData(DiskAction.Grow)]
    [InlineData(DiskAction.Create)]
    [InlineData(DiskAction.KeepVmDisks)]
    [InlineData(DiskAction.DeleteVm)]
    public void ChangesRequireStoppedManagedVmAndCompleteInventory(DiskAction action)
    {
        var r = action switch
        {
            DiskAction.Attach => new DiskRequest(action, Vm.Id, Disk with { Guest = null }),
            DiskAction.Create => new(action, Vm.Id, SizeGiB: 4),
            DiskAction.KeepVmDisks or DiskAction.DeleteVm => new(action, Vm.Id) { Attached = [Disk] },
            _ => new(action, Vm.Id, Disk, 4)
        };
        Assert.Equal(Vm, GuestDisks.Validate(r, Host));
        foreach (var state in new[] { Vm with { State = "running" }, Vm with { Managed = false }, Vm with { State = "paused" } })
            Assert.Throws<InvalidOperationException>(() => GuestDisks.Validate(r, Host with { Guests = [state] }));
        Assert.Throws<InvalidOperationException>(() => GuestDisks.Validate(r, Host with { GuestInventoryComplete = false }));
    }

    [Fact]
    public void ProtectedDisksCanOnlyBeKept()
    {
        var blocked = Disk with { Blocked = "Shared" };
        var remove = new DiskRequest(DiskAction.DeleteVm, Vm.Id) { Attached = [blocked] };
        Assert.Throws<InvalidOperationException>(() => GuestDisks.Validate(remove, Host));
        Assert.Equal(Vm, GuestDisks.Validate(remove with { Action = DiskAction.KeepVmDisks }, Host));
        Assert.Throws<InvalidOperationException>(() => GuestDisks.Validate(remove with { Attached = null }, Host));
        Assert.Throws<InvalidOperationException>(() => GuestDisks.Validate(new(DiskAction.Detach, Vm.Id, blocked), Host));
        Assert.Throws<InvalidOperationException>(() => GuestDisks.Validate(new(DiskAction.Delete, Guid.Empty, Disk), Host));
        Assert.Throws<InvalidOperationException>(() => GuestDisks.Validate(new(DiskAction.Delete, Guid.Empty, blocked with { Guest = null }), Host));
        Assert.Null(GuestDisks.Validate(new(DiskAction.Delete, Guid.Empty, Disk with { Guest = null }), Host));
    }

    [Fact]
    public void SizeIsPerDiskWithHostReserve()
    {
        Assert.Equal(Vm, GuestDisks.Validate(new(DiskAction.Grow, Vm.Id, Disk, 3), Host));
        foreach (var invalid in new[] { 0, 1, 2, 37, int.MaxValue })
            Assert.Throws<InvalidOperationException>(() => GuestDisks.Validate(new(DiskAction.Grow, Vm.Id, Disk, invalid), Host));
        Assert.Throws<InvalidOperationException>(() => GuestDisks.Validate(new(DiskAction.Create, Vm.Id, SizeGiB: 37), Host));
    }
}
