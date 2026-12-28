// Copyright (c) 2026 LMS Developer. All rights reserved.
// Applicable licence and release scope: see LICENSE.md for details.

using Notice = LinuxMadeSane.Infrastructure.Services.Notifications.Activity;
using NotificationEvents = LinuxMadeSane.Infrastructure.Services.Notifications.NotificationEvents;
using System.Globalization;
using System.Text.RegularExpressions;
using LinuxMadeSane.Core.Abstractions;
using LinuxMadeSane.Core.Models.RdpOptimizer;

namespace LinuxMadeSane.Infrastructure.Services;

public sealed record UpdateCleanupPlan(string Running, string? Fallback, long CacheBytes, long KernelBytes, string[] Packages);
public enum CleanupTarget { Downloads, OldKernels }

public sealed partial class UpdateCleanupService(ISavedCredentialAccessContext access, LinuxHostSystemUpdateService updates,
    ILinuxCommandRunner commands,
    NotificationEvents? notices = null)
{
    public Task<UpdateCleanupPlan> PreviewAsync(CancellationToken ct = default) =>
        updates.WithUpdateLockAsync(() => InspectAsync(ct), ct);

    public Task<string> ApplyAsync(UpdateCleanupPlan approved, CleanupTarget target) =>
        notices is null ? ApplyCoreAsync(approved, target) :
        notices.TrackAsync(Notice.CleanupDone, Notice.CleanupFailed, () => ApplyCoreAsync(approved, target));

    private Task<string> ApplyCoreAsync(UpdateCleanupPlan approved, CleanupTarget target) =>
        updates.WithUpdateLockAsync(async () =>
        {
            // Do not trust the list from the UI. Authorise and recalculate under the
            // same lock held by package updates, release upgrades and APT repairs.
            var fresh = await InspectAsync(default);
            if (target == CleanupTarget.Downloads)
            {
                if (fresh.CacheBytes == 0 || fresh.CacheBytes != approved.CacheBytes)
                    throw new InvalidOperationException("The download cache changed. Check again.");
                await RunAsync("apt-get", ["clean"], "Clear downloaded package archives", default, true);
                return "Cleared downloaded packages. Installed software is unchanged.";
            }
            if (target != CleanupTarget.OldKernels || fresh.Packages.Length == 0 ||
                fresh.Running != approved.Running || fresh.Fallback != approved.Fallback ||
                !fresh.Packages.SequenceEqual(approved.Packages))
                throw new InvalidOperationException("The kernel list changed. Review the cleanup again.");

            var check = await RunAsync("env", ["LC_ALL=C", "apt-get", "--simulate", "purge", .. fresh.Packages],
                "Check dependencies before cleanup", default);
            if (!Removals(check).SetEquals(fresh.Packages) || check.Split('\n').Any(l => l.StartsWith("Inst ") || l.StartsWith("Conf ")))
                throw new InvalidOperationException("APT requires other package changes. No kernels were removed.");

            // dpkg accepts exactly these installed names and cannot expand the
            // transaction to unrelated dependencies. Never force dependency checks.
            await RunAsync("env", ["DEBIAN_FRONTEND=noninteractive", "dpkg", "--purge", .. fresh.Packages],
                "Remove reviewed old kernel packages", default, true);
            return $"Removed {fresh.Packages.Length} old kernel packages. Kept {fresh.Running} and {fresh.Fallback}.";
        }, default);

    private async Task<UpdateCleanupPlan> InspectAsync(CancellationToken ct)
    {
        if (await access.GetAuthenticatedUserIdAsync(ct) is null)
            throw new UnauthorizedAccessException("Administrator access is required for cleanup.");
        var running = (await RunAsync("uname", ["-r"], "Read the running kernel", ct)).Trim();
        var inventory = await RunAsync("dpkg-query",
            ["-W", "-f=${db:Status-Abbrev}\\t${Package}\\t${Installed-Size}\\n", "linux-*"],
            "Read installed kernel packages", ct);
        var simulation = await RunAsync("env", ["LC_ALL=C", "apt-get", "--simulate", "--purge", "autoremove"],
            "Check APT removal candidates", ct);
        const string archives = "/var/cache/apt/archives";
        var cacheBytes = 0L;
        if (Directory.Exists(archives))
        {
            var cache = await RunAsync("apt-config", ["shell", "DIR", "Dir::Cache::archives/d"], "Check the APT cache path", ct);
            if (cache.Trim() == $"DIR='{archives}/'")
                cacheBytes = new DirectoryInfo(archives).EnumerateFiles("*.deb").Where(f => f.LinkTarget is null).Sum(f => f.Length);
        }
        var plan = Plan(running, inventory, simulation, cacheBytes);
        if (plan.Packages.Length == 0) return plan;

        // Requiring a previous boot image is deliberately conservative for custom layouts.
        var image = await commands.RunAsync(new("test", ["-s", "/boot/vmlinuz-" + plan.Fallback], false,
            TimeSpan.FromSeconds(5), "Check the fallback kernel image"), false, ct);
        return image.ExitCode == 0 ? plan : new(running, null, cacheBytes, 0, []);
    }

    private async Task<string> RunAsync(string file, string[] args, string description, CancellationToken ct, bool apply = false)
    {
        var result = await commands.RunAsync(new LinuxCommandRequest(file, args, apply,
            apply ? TimeSpan.FromMinutes(30) : TimeSpan.FromSeconds(60), description), false, ct);
        if (result.ExitCode != 0)
            throw new InvalidOperationException($"{description} failed. Check the APT and dpkg status in Package Updates before retrying.");
        return result.StandardOutput;
    }

    private static HashSet<string> Removals(string simulation) =>
        simulation.Split('\n')
            .Select(line => line.Split(' ', StringSplitOptions.RemoveEmptyEntries))
            .Where(parts => parts.Length >= 2 && parts[0] is "Purg" or "Remv")
            .Select(parts => parts[1]).ToHashSet(StringComparer.Ordinal);

    // Only standard, versioned image packages of the running flavour qualify.
    // Unknown version layouts, held images and shared headers are left alone.
    [GeneratedRegex(@"\A(?<version>\d+\.\d+\.\d+)-(?<abi>\d+)-(?<flavour>[a-z0-9][a-z0-9-]*)\z")]
    private static partial Regex Release();

    internal static UpdateCleanupPlan Plan(string running, string inventory, string simulation, long cacheBytes)
    {
        UpdateCleanupPlan NoKernels() => new(running, null, cacheBytes, 0, []);
        var current = Release().Match(running);
        if (!current.Success) return NoKernels();
        var packages = new Dictionary<string, long>(StringComparer.Ordinal);
        var candidates = Removals(simulation);
        foreach (var line in inventory.Split('\n'))
        {
            var fields = line.Split('\t');
            if (fields.Length == 3 && fields[0] == "ii " && long.TryParse(fields[2], out var kib) && kib > 0)
                packages[fields[1]] = checked(kib * 1024);
        }
        var images = new Dictionary<string, Version>(StringComparer.Ordinal);
        foreach (var name in packages.Keys)
        {
            if (!name.StartsWith("linux-image-", StringComparison.Ordinal)) continue;
            var release = name["linux-image-".Length..];
            if (release.StartsWith("unsigned-", StringComparison.Ordinal)) release = release["unsigned-".Length..];
            var parts = Release().Match(release);
            if (parts.Success && parts.Groups["flavour"].Value == current.Groups["flavour"].Value &&
                Version.TryParse(parts.Groups["version"].Value + "." + parts.Groups["abi"].Value, out var version))
                images[release] = version;
        }
        if (!images.TryGetValue(running, out var active)) return NoKernels();
        var older = images.Where(p => p.Value < active).OrderByDescending(p => p.Value).Select(p => p.Key).ToArray();
        if (older.Length == 0) return NoKernels();
        var list = new List<string>();
        foreach (var release in older.Skip(1))
        {
            var names = new[] { "linux-image-", "linux-image-unsigned-", "linux-modules-extra-", "linux-modules-", "linux-headers-" }
                .Select(prefix => prefix + release).Where(packages.ContainsKey).ToArray();
            if (names.All(candidates.Contains)) list.AddRange(names);
        }
        return new(running, older[0], cacheBytes, list.Sum(p => packages[p]), list.ToArray());
    }
}

public sealed partial class LinuxHostSystemUpdateService
{
    internal async Task<T> WithUpdateLockAsync<T>(Func<Task<T>> action, CancellationToken ct)
    {
        if (!await operationLock.WaitAsync(0, ct))
            throw new InvalidOperationException("Another package operation is running. Wait for it to finish and try again.");
        try { return await action(); }
        finally { operationLock.Release(); }
    }
}
