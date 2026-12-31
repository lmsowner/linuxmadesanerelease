// Copyright (c) 2026 LMS Developer. See LICENSE.md.
using System.Text.Json;
using LinuxMadeSane.Core.Abstractions;

namespace LinuxMadeSane.Web.Services.Virtualisation;

public sealed record SnapshotRequest(Guid Guest, Guid? Restore = null);
internal sealed record DiskPoint(Guid Id, DateTimeOffset Created);

public sealed class GuestSnapshots(ILinuxCommandRunner runner)
{
    private static string Disk(Guid id) => $"{Provisioner.Folder(id)}/disk.qcow2";
    internal static DiskPoint[] Points(string json)
    {
        using var info = JsonDocument.Parse(json);
        if (!info.RootElement.TryGetProperty("snapshots", out var list)) return [];
        var points = new List<DiskPoint>();
        foreach (var row in list.EnumerateArray())
        {
            if (row.GetProperty("name").GetString() is not string name || !name.StartsWith("lms-", StringComparison.Ordinal)
                || !Guid.TryParseExact(name[4..], "N", out var id) || id == Guid.Empty || points.Any(p => p.Id == id)
                || row.GetProperty("vm-state-size").GetInt64() != 0)
                throw new InvalidOperationException("This disk has other snapshots. Manage those in the original tool.");
            points.Add(new(id, DateTimeOffset.FromUnixTimeSeconds(row.GetProperty("date-sec").GetInt64())));
        }
        return points.OrderByDescending(p => p.Created).ToArray();
    }

    private static async Task<DiskPoint[]> Read(VirtualCommand cmd, Guid id) =>
        Points(await cmd.Run("qemu-img", ["info", "-f", "qcow2", "--output=json", Disk(id)], "Read disk snapshots"));

    internal async Task<DiskPoint[]> InspectAsync(Guid id, HostInventory host, CancellationToken token)
    {
        var cmd = new VirtualCommand(runner, token);
        if (!host.Libvirt || !host.GuestInventoryComplete || !host.Guests.Any(g => g.Id == id && g.Managed && g.State == "shut off"))
            throw new InvalidOperationException("Refresh the machine list and shut down this machine before taking a snapshot.");
        await BackupPlanner.CheckSnapshotSourceAsync(cmd, id, host);
        if ((await cmd.Virsh("snapshot-list", id.ToString(), "--name")).Length != 0)
            throw new InvalidOperationException("This machine already uses libvirt snapshots.");
        foreach (var other in host.Guests.Where(g => g.Id != id))
        {
            foreach (var flag in other.State == "shut off" ? new[] { "--inactive" } : new[] { "--inactive", "--migratable" })
            {
                var domain = InventoryReader.Xml(await cmd.Virsh("dumpxml", other.Id.ToString(), flag));
                if (domain == null || domain.Descendants("source").Any(s => (string?)s.Attribute("file") == Disk(id)))
                    throw new InvalidOperationException("This disk may also be used by another machine. Do not restore it in place.");
            }
        }
        return await Read(cmd, id);
    }

    internal async Task<string> ReviewAsync(SnapshotRequest request, HostInventory host, CancellationToken token)
    {
        var points = await InspectAsync(request.Guest, host, token);
        if (host.FreeGiB < 5 || points.Length >= 16)
            throw new InvalidOperationException("Keep at least 5 GiB free. This disk supports up to 16 LMS recovery points. Use a separate backup if space is tight.");
        var vm = host.Guests.Single(g => g.Id == request.Guest);
        var name = $"{vm.Name} ({vm.Id})";
        if (request.Restore == null)
            return $"Take a disk snapshot of {name}. It shares this disk, uses more space as files change and cannot protect against drive failure. It does not include firmware or machine settings.";
        var point = points.SingleOrDefault(p => p.Id == request.Restore)
            ?? throw new InvalidOperationException("This snapshot is no longer available.");
        return $"Replace files on {name} with the disk state from {point.Created:u} ({point.Id}). Newer files and passwords will be replaced. LMS saves the current state on the same disk first. Make a separate backup before continuing.";
    }

    internal async Task ExecuteAsync(SnapshotRequest request, HostInventory host, Guid job, CancellationToken token)
    {
        var cmd = new VirtualCommand(runner, token);
        await ReviewAsync(request, host, token);
        var file = Disk(request.Guest);
        async Task Snapshot(string flag, Guid point) =>
            await cmd.Run("qemu-img", ["snapshot", "--image-opts", flag, $"lms-{point:N}", $"driver=qcow2,file.driver=file,file.filename={file}"], "Change disk snapshot", 600);
        await Snapshot("-c", job);
        if (!(await Read(cmd, request.Guest)).Any(p => p.Id == job))
            throw new InvalidOperationException("The new snapshot could not be verified. No restore was attempted.");
        if (request.Restore is not Guid restore) return;
        try
        {
            await Snapshot("-a", restore);
            await cmd.Run("qemu-img", ["check", "-f", "qcow2", file], "Verify restored disk", 900);
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException($"Keep this machine stopped. Check the disk before starting it. The pre-restore snapshot is {job}.", ex);
        }
    }
}
