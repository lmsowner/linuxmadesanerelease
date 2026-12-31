// Copyright (c) 2026 LMS Developer. See LICENSE.md.
using LinuxMadeSane.Core.Abstractions;
using Microsoft.Data.Sqlite;
using System.Text.Json;

namespace LinuxMadeSane.Web.Services.Virtualisation;

public sealed record VirtualJob(Guid Id, Guid Administrator, DateTimeOffset Started, string Action, string Review, string Status, string Message)
{
    public DateTimeOffset? Finished { get; init; }
}
public sealed record VirtualReview(Guid Id, string Action, string Summary, DateTimeOffset Expires)
{
    internal VmSizing? Sizing { get; init; }
    internal bool Eject { get; init; }
    internal bool SimpleReview { get; init; }
    internal bool DeletesStorage { get; init; }
}
public sealed record SetupRequest;
public sealed record MediaRequest(string ImageId)
{
    internal bool FromLink { get; init; }
}

// Idle hosts do no work. A file lease covers admission to completion, including across CE processes.
public sealed class VirtualJournal(IConfiguration configuration, ILogger<VirtualJournal> logger)
{
    private string DirectoryPath
    {
        get
        {
            var db = new SqliteConnectionStringBuilder(configuration.GetConnectionString("LinuxMadeSane")
                ?? "Data Source=data/linuxmadesane.db");
            return Path.Combine(Path.GetDirectoryName(Path.GetFullPath(db.DataSource))!, "virtualisation");
        }
    }

    private FileStream Claim()
    {
        if (OperatingSystem.IsLinux())
            Directory.CreateDirectory(DirectoryPath, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        else Directory.CreateDirectory(DirectoryPath);
        return new FileStream(Path.Combine(DirectoryPath, "operation.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
    }

    internal FileStream? TryClaimCleanup()
    {
        try { return Claim(); }
        catch (IOException) { return null; }
    }

    private VirtualJob[] Read() => Directory.EnumerateFiles(DirectoryPath, "*.json")
        .Select(p => JsonSerializer.Deserialize<VirtualJob>(File.ReadAllBytes(p)) ?? throw new InvalidDataException())
        .OrderByDescending(x => x.Started).ToArray();

    private void Save(VirtualJob job)
    {
        string path = Path.Combine(DirectoryPath, $"{job.Id:N}.json");
        using (var stream = new FileStream(path + ".tmp", FileMode.Create, FileAccess.Write, FileShare.None))
        {
            JsonSerializer.Serialize(stream, job);
            stream.Flush(true);
        }
        File.Move(path + ".tmp", path, true);
    }

    internal VirtualJob[] History()
    {
        if (!Directory.Exists(DirectoryPath)) return [];
        FileStream lease;
        try { lease = Claim(); }
        catch (IOException) { return Read(); }
        using (lease)
        {
            var jobs = Read();
            for (int i = 0; i < jobs.Length; ++i)
                if (jobs[i].Status == "Running")
                {
                    jobs[i] = jobs[i] with { Status = "Interrupted",
                        Message = "Refresh the host and compare its current state with this review. Check retained files and services before retrying. Nothing will be replayed." };
                    Save(jobs[i]);
                }
            return jobs;
        }
    }

    internal void Start(VirtualJob job, Func<Action<string>, Task> execute)
    {
        FileStream lease;
        try { lease = Claim(); }
        catch (IOException) { throw new InvalidOperationException("Another change is in progress or the operation log is unavailable."); }
        try
        {
            var jobs = Read();
            if (jobs.Any(j => j.Id == job.Id || j.Status == "Running"))
                throw new InvalidOperationException("Refresh the operation history before trying again.");
            foreach (var old in jobs.Skip(29)) File.Delete(Path.Combine(DirectoryPath, $"{old.Id:N}.json"));
            Save(job);
            logger.LogInformation("Virtualisation {Id} started by {Actor} ({Action})", job.Id, job.Administrator, job.Action);
            // No HttpContext, circuit or ambient credentials are needed by the worker.
            using (ExecutionContext.SuppressFlow())
                _ = Task.Run(async () =>
                {
                    using (lease)
                    {
                        var result = job;
                        try
                        {
                            await execute(stage =>
                            {
                                result = result with { Message = stage };
                                Save(result);
                            });
                            result = job with { Status = "Completed", Message = "Refresh to see the current state." };
                        }
                        catch (ShutdownPendingException pending)
                        {
                            result = job with { Status = "Sent", Message = pending.Message };
                        }
                        catch (Exception e)
                        {
                            result = job with { Status = "Failed", Message = e is InvalidOperationException ? e.Message :
                                "Check the host, service logs and retained resources before retrying." };
                        }
                        try { Save(result with { Finished = DateTimeOffset.UtcNow }); }
                        catch (Exception) { logger.LogError("Could not persist virtualisation result for {JobId}", job.Id); }
                        logger.LogInformation("Virtualisation {Id} finished ({Status})", job.Id, result.Status);
                    }
                });
        }
        catch { lease.Dispose(); throw; }
    }
}

public sealed class VirtualOperations(IHostAdministrationContext access, VirtualInventory inventory,
    VirtualJournal journal, IServiceScopeFactory scopes, GuestConnections connections)
{
    private sealed record Pending(Guid Actor, object Request, VirtualReview Review);
    private Pending? pending;

    internal static async Task<Guid?> AdministratorAsync(IHostAdministrationContext context, CancellationToken token)
    {
        var actor = await context.GetAdministratorIdAsync(token);
        // Temporary setup and recovery grants also use the local identifier.
        return actor == Guid.Empty && context is not HostAdministrationContext { AdmittedDirectly: true }
            ? null : actor;
    }

    internal static async Task<Guid> RequireAdministrator(IHostAdministrationContext context, CancellationToken token) =>
        await AdministratorAsync(context, token) ?? throw new UnauthorizedAccessException();

    private Task<Guid> Actor(CancellationToken token) => RequireAdministrator(access, token);

    internal async Task<bool> CanChangeAsync(CancellationToken token) =>
        await AdministratorAsync(access, token) != null;

    public async Task<VirtualJob[]> HistoryAsync(CancellationToken token)
    {
        await Actor(token);
        var jobs = journal.History();
        if (jobs.FirstOrDefault() is { Status: "Running", Action: VirtualSetup.Title } setup)
            jobs[0] = setup with { Message = await VirtualSetup.ReadStageAsync(token) };
        return jobs;
    }

    internal async Task<VmDisk[]> DisksAsync(CancellationToken token)
    {
        var actor = await Actor(token);
        await using var scope = scopes.CreateAsyncScope();
        var disks = await scope.ServiceProvider.GetRequiredService<GuestDisks>().ListAsync(token);
        if (actor != await Actor(token)) throw new UnauthorizedAccessException();
        return disks;
    }

    internal async Task<DiskPoint[]> SnapshotsAsync(Guid id, CancellationToken token)
    {
        await Actor(token);
        var host = await inventory.ReadAsync(token);
        await using var scope = scopes.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<GuestSnapshots>().InspectAsync(id, host, token);
    }

    private async Task<(string Title, string Summary)> Describe(object request, HostInventory host, CancellationToken token)
    {
        await using var scope = scopes.CreateAsyncScope();
        var services = scope.ServiceProvider;
        if (request is (MediaRequest { FromLink: false } or MediaLink { FromPicker: true }) && await OsDiscovery.ConfiguredAsync(services, token) == null)
            throw new InvalidOperationException("Enable an AI provider to use the picker or paste a direct image link.");
        if (request is AdapterRequest adapter)
        {
            var review = await services.GetRequiredService<GuestDevices>().ReviewAsync(adapter, host, token);
            var routes = await connections.LinkedRouteNamesAsync(adapter.Guest, token);
            if ((!adapter.Add || adapter.Move) && routes.Length != 0)
                throw new InvalidOperationException("Review these Edge Gateway routes before disconnecting the machine. " + string.Join(", ", routes));
            return (adapter.Move ? "Move adapter" : adapter.Add ? "Add adapter" : "Remove adapter", review);
        }
        if (request is DiskRequest { RemovesVm: true } remove)
        {
            var linked = await connections.LinkedRouteNamesAsync(remove.Guest, token);
            if (linked.Length != 0)
                throw new InvalidOperationException("Remove or redirect these Edge Gateway routes first. " + string.Join(", ", linked));
        }
        return request switch
        {
            PciRequest pci => (pci.Attach ? "Attach PCI device" : "Detach PCI device", await services.GetRequiredService<GuestPci>().ReviewAsync(pci, host, token)),
            DiskRequest disk => (disk.Title, await services.GetRequiredService<GuestDisks>().ReviewAsync(disk, host, token)),
            SnapshotRequest p => (p.Restore == null ? "Take snapshot" : "Restore snapshot", await services.GetRequiredService<GuestSnapshots>().ReviewAsync(p, host, token)),
            BackupRequest b => (b.ArchiveId == null ? "Create recovery copy" : "Restore recovery copy", await services.GetRequiredService<BackupPlanner>().ReviewAsync(b, host, token)),
            InsertIso insert => ("Insert media", await services.GetRequiredService<Provisioner>().ReviewInsertAsync(insert, host, token)),
            GuestRequest g => (GuestLifecycle.Label(g.Action), await services.GetRequiredService<GuestLifecycle>().ReviewAsync(g, host, token)),
            SetupRequest => (VirtualSetup.Title, await services.GetRequiredService<VirtualSetup>().ReviewAsync(host, token)),
            RemoveMediaRequest removal => ("Remove download", await services.GetRequiredService<Provisioner>().CheckCacheAsync(removal, token)),
            MediaLink link => Provisioner.ReviewLink(host, link),
            MediaRequest media => await services.GetRequiredService<Provisioner>().ReviewMediaAsync(host, media, token),
            ProvisionRequest r => ("Create virtual machine", await services.GetRequiredService<Provisioner>().ReviewAsync(r, host, token)),
            DeleteNetworkRequest deletion => ("Delete network",
                await services.GetRequiredService<NetworkPlanner>().ReviewRemovalAsync(deletion, host, token)),
            NetworkRequest n => (n.StartDefaultId.HasValue ? "Start default network" : "Create network",
                await services.GetRequiredService<NetworkPlanner>().ReviewAsync(n, host, token)),
            _ => throw new InvalidOperationException("Unknown virtualisation action.")
        };
    }

    public async Task<VirtualReview> ReviewAsync(object request, CancellationToken token, ProvisionSize? suggestion = null)
    {
        var actor = await Actor(token);
        var host = await inventory.ReadAsync(token);
        if (request is GuestRequest { Action: GuestAction.Eject, Media: null } eject)
            request = eject with { Media = host.Guests.SingleOrDefault(g => g.Id == eject.Id)?.Media };
        if (request is MediaLink link) request = await Provisioner.PrepareLinkAsync(host, link, token);
        var (title, summary) = await Describe(request, host, token);
        if (actor != await Actor(token)) throw new UnauthorizedAccessException();
        var image = request switch
        {
            MediaRequest media => Provisioner.Resolve(host, media),
            MediaLink linkRequest => Provisioner.Linked(host.Architecture, linkRequest),
            _ => null
        };
        VmSizing? sizing = null;
        if (image != null)
        {
            await using var scope = scopes.CreateAsyncScope();
            sizing = new(host, image, scope.ServiceProvider.GetRequiredService<Provisioner>().Sizes(), suggestion);
        }
        var review = new VirtualReview(Guid.NewGuid(), title, summary, DateTimeOffset.UtcNow.AddMinutes(5))
        {
            Sizing = sizing,
            Eject = request is GuestRequest { Action: GuestAction.Eject },
            SimpleReview = request is InsertIso or GuestRequest { Action: GuestAction.Eject or GuestAction.Resize or GuestAction.ToUefi or GuestAction.ToBios }
                or DiskRequest { Action: DiskAction.Attach or DiskAction.Detach or DiskAction.Create },
            DeletesStorage = request is DiskRequest { Action: DiskAction.Delete or DiskAction.DeleteVm }
        };
        Interlocked.Exchange(ref pending, new(actor, request, review));
        return review;
    }

    internal void DiscardReview(Guid id)
    {
        var current = Volatile.Read(ref pending);
        if (current?.Review.Id == id) Interlocked.CompareExchange(ref pending, null, current);
    }

    public async Task ConfirmAsync(Guid id, CancellationToken token, ProvisionSize? size = null)
    {
        var plan = Interlocked.Exchange(ref pending, null);
        if (plan == null || plan.Review.Id != id || plan.Actor != await Actor(token))
            throw new UnauthorizedAccessException();
        var host = await inventory.ReadAsync(token);
        var check = await Describe(plan.Request, host, token);
        if (check.Summary != plan.Review.Summary || plan.Review.Expires <= DateTimeOffset.UtcNow)
            throw new InvalidOperationException("The plan changed or expired. Review it again.");
        if (plan.Actor != await Actor(token)) throw new UnauthorizedAccessException();
        token.ThrowIfCancellationRequested();
        var summary = check.Summary;
        if (size != null)
        {
            if (plan.Review.Sizing?.Image is not { } image || image.Architecture != host.Architecture ||
                !new VmSizing(host, image, []).Fits(size))
                throw new InvalidOperationException("Host capacity changed. Select the installation again to check the VM size.");
            size = size with { Name = "Custom" };
            summary += $"\nPlanned VM size · {VmSizing.Summary(size)}";
        }
        var factory = scopes;
        journal.Start(new(id, plan.Actor, DateTimeOffset.UtcNow, check.Title, summary, "Running",
            "Applying changes…"), report => Run(factory, plan.Request, host, id, report, size));
    }

    private static async Task Run(IServiceScopeFactory factory, object request, HostInventory host, Guid id, Action<string> report, ProvisionSize? size)
    {
        await using var scope = factory.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var token = services.GetRequiredService<IHostApplicationLifetime>().ApplicationStopping;
        if (request is GuestRequest)
            services.GetRequiredService<GuestLifecycle>().Report = report;
        if (request is InsertIso or MediaLink or MediaRequest or ProvisionRequest)
            services.GetRequiredService<Provisioner>().Report = report;
        await (request switch
        {
            PciRequest pci => services.GetRequiredService<GuestPci>().ApplyAsync(pci, host, token),
            DiskRequest disk => services.GetRequiredService<GuestDisks>().ExecuteAsync(disk, host, token),
            AdapterRequest adapter => services.GetRequiredService<GuestDevices>().ExecuteAsync(adapter, host, token),
            SnapshotRequest p => services.GetRequiredService<GuestSnapshots>().ExecuteAsync(p, host, id, token),
            BackupRequest b => services.GetRequiredService<BackupPlanner>().ExecuteAsync(b, host, id, token),
            InsertIso insert => services.GetRequiredService<Provisioner>().InsertAsync(insert, host, token),
            GuestRequest g => services.GetRequiredService<GuestLifecycle>().ExecuteAsync(g, host, token),
            SetupRequest => services.GetRequiredService<VirtualSetup>().ExecuteAsync(host, token),
            RemoveMediaRequest removal => services.GetRequiredService<Provisioner>().CheckCacheAsync(removal, token, remove: true),
            MediaLink link => services.GetRequiredService<Provisioner>().ImportLinkAsync(host, link, id, token, size),
            MediaRequest media => services.GetRequiredService<Provisioner>().ImportMediaAsync(host, media, id, token, size),
            ProvisionRequest r => services.GetRequiredService<Provisioner>().ExecuteAsync(r, host, id, token),
            DeleteNetworkRequest deletion => services.GetRequiredService<NetworkPlanner>().RemoveAsync(deletion, host, token),
            NetworkRequest n => services.GetRequiredService<NetworkPlanner>().ExecuteAsync(n, host, id, token),
            _ => throw new InvalidOperationException("Unknown virtualisation action.")
        });
    }
}
