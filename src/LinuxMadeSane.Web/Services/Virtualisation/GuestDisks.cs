// Copyright (c) 2026 LMS Developer. See LICENSE.md.
using System.Text.Json;
using LinuxMadeSane.Core.Abstractions;

namespace LinuxMadeSane.Web.Services.Virtualisation;

public sealed record VmDisk(string Key, string Name, long SizeGiB, long UsedMiB, Guid? Guest,
    string Target, string? Blocked, string Stamp);

public enum DiskAction { Create, Attach, Detach, Grow, Delete, DeleteVm, KeepVmDisks }
public sealed record DiskRequest(DiskAction Action, Guid Guest, VmDisk? Disk = null, int SizeGiB = 0)
{
    public VmDisk[]? Attached { get; init; }
    internal bool RemovesVm => Action is DiskAction.DeleteVm or DiskAction.KeepVmDisks;
    internal string Title => Action switch
    {
        DiskAction.Create => "Create and attach disk",
        DiskAction.Attach => "Attach disk",
        DiskAction.Detach => "Detach disk",
        DiskAction.Grow => "Expand disk",
        DiskAction.Delete => "Delete disk",
        DiskAction.DeleteVm => "Delete VM and disks",
        DiskAction.KeepVmDisks => "Delete VM and keep disks",
        _ => throw new InvalidOperationException("Choose a disk action.")
    };
}

public sealed class GuestDisks(ILinuxCommandRunner runner)
{
    private sealed record Result(VmDisk[]? Disks, string? Summary, string? Error);

    internal static GuestInfo? Validate(DiskRequest request, HostInventory host)
    {
        if (!host.Libvirt || !host.GuestInventoryComplete)
            throw new InvalidOperationException("Refresh to check all machines before changing disks.");
        var vm = request.Guest == Guid.Empty ? null : host.Guests.SingleOrDefault(g => g.Id == request.Guest);
        if (request.Action == DiskAction.Delete ? request.Guest != Guid.Empty :
            vm is not { Managed: true, State: "shut off" })
            throw new InvalidOperationException("Choose a stopped LMS machine.");

        var disk = request.Disk;
        bool valid = request.Action switch
        {
            DiskAction.Create => disk == null && request.SizeGiB is > 0 and <= 65536 && request.SizeGiB <= host.FreeGiB - 4,
            DiskAction.Delete or DiskAction.Attach => disk is { Guest: null, Blocked: null },
            DiskAction.Detach or DiskAction.Grow => disk is { Blocked: null } && disk.Guest == request.Guest,
            DiskAction.KeepVmDisks or DiskAction.DeleteVm => request.Attached != null && disk == null &&
                request.Attached.All(d => d.Guest == request.Guest && (d.Blocked == null || request.Action == DiskAction.KeepVmDisks)),
            _ => false
        };
        if (!valid) throw new InvalidOperationException("Check the selected disks and available space. Leave 4 GiB free for the host.");
        if (request.Action == DiskAction.Grow)
            GuestDevices.Capacity(vm! with { DiskGiB = disk!.SizeGiB }, host, request.SizeGiB);
        return vm;
    }

    private async Task<Result> RunAsync(DiskRequest? request, string? name, bool apply, CancellationToken token)
    {
        using var stream = typeof(GuestDisks).Assembly.GetManifestResourceStream("Lms.Virtualisation.Disks")!;
        using var reader = new StreamReader(stream);
        var script = await reader.ReadToEndAsync(token);
        var input = JsonSerializer.Serialize(new { Action = request?.Action.ToString(), Request = request, Name = name, Apply = apply });
        var output = await new VirtualCommand(runner, token).Run("python3", ["-I", "-c", script],
            "Check VM disks", 120, input);
        var result = JsonSerializer.Deserialize<Result>(output);
        if (result == null || result.Error != null)
            throw new InvalidOperationException(result?.Error ?? "Could not verify the disk inventory.");
        return result;
    }

    internal async Task<VmDisk[]> ListAsync(CancellationToken token) =>
        (await RunAsync(null, null, false, token)).Disks ?? throw new InvalidOperationException("Refresh the disk list.");

    internal async Task<string> ReviewAsync(DiskRequest r, HostInventory host, CancellationToken token) =>
        (await RunAsync(r, Validate(r, host)?.Name, false, token)).Summary ?? throw new InvalidOperationException("Review the disk again.");

    internal async Task ExecuteAsync(DiskRequest r, HostInventory host, CancellationToken token) =>
        await RunAsync(r, Validate(r, host)?.Name, true, token);
}
