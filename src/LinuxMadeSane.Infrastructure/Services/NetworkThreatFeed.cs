// Copyright (c) 2026 LMS Developer. All rights reserved.
// Applicable licence and release scope: see LICENSE.md for details.

// Copyright (c) 2026 LMS Developer. All rights reserved.
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using LinuxMadeSane.Infrastructure.Persistence;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using LinuxMadeSane.Connect.Protocol.Models;
using static LinuxMadeSane.Infrastructure.Services.MirageThreatSource;

namespace LinuxMadeSane.Infrastructure.Services;

// Each provider declares its data origin. Downstream mirrors of an origin never increase confidence.
public sealed class NetworkThreatFeed(IServiceScopeFactory scopes, IConfiguration config, TimeProvider clock, ILogger<NetworkThreatFeed> log) : BackgroundService
{
    private const string Key = "defence:network:mirage";
    private volatile ThreatFeedSnapshot snapshot = ThreatFeedSnapshot.Empty;
    public static bool PublicHost(string address) => !address.Contains('/') && PublicNetwork(address, out _);
    public static bool ValidPublicIndicator(string address) => PublicNetwork(address, out var net) && net.ToString() == address;
    public ThreatFeedSnapshot Snapshot => snapshot;
    private volatile ThreatIndicator[] local = [];
    public Func<ThreatFeedSnapshot, CancellationToken, Task<ThreatFeedSnapshot?>>? ReadPortalCache { get; set; }
    public string LocalHealth { get; private set; } = "No local provider configured";
    public ThreatIndicator[] Active(long now) => snapshot.Indicators.Concat(local).Where(i => i.Expires > now).ToArray();
    private DateTime localWrite;
    private string? localPath;
    private async Task RefreshLocalAsync(long now, LinuxMadeSaneDbContext db, CancellationToken ct)
    {
        const string cacheKey = "defence:network:local-feed";
        var path = config["ActiveDefence:LocalIndicatorFile"];
        if (string.IsNullOrWhiteSpace(path))
        {
            if (localPath != null) { local = []; localPath = null; localWrite = default; LocalHealth = "No local provider configured"; }
            return;
        }
        var identity = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(path)));
        if (localPath != identity)
        {
            var cached = await db.InfrastructureStates.FindAsync([cacheKey], ct);
            local = [];
            if (cached != null && JsonSerializer.Deserialize<LocalFeedCache>(cached.Json) is { } prior && prior.Identity == identity) local = prior.Rows;
            localWrite = default; localPath = identity;
        }
        var before = localWrite;
        ReadLocal(now);
        if (before != localWrite)
        {
            var record = await db.InfrastructureStates.FindAsync([cacheKey], ct);
            if (record == null) { record = new() { Key = cacheKey }; db.InfrastructureStates.Add(record); }
            record.Json = JsonSerializer.Serialize(new LocalFeedCache(identity, local)); record.UpdatedAtUtc = clock.GetUtcNow();
            try { await db.SaveChangesAsync(ct); } catch { localWrite = default; throw; }
        }
    }
    private sealed record LocalFeedCache(string Identity, ThreatIndicator[] Rows);
    private void ReadLocal(long now)
    {
        var path = config["ActiveDefence:LocalIndicatorFile"];
        if (string.IsNullOrWhiteSpace(path)) return;
        try
        {
            var info = new FileInfo(path);
            if (info.Length > MaxBytes) throw new InvalidDataException();
            if (info.LastWriteTimeUtc == localWrite) return;
            using var stream = info.OpenRead();
            var rows = JsonSerializer.Deserialize<ThreatIndicator[]>(stream) ?? [];
            if (rows.Length is 0 or > 20000 || rows.Any(i => i == null || !PublicNetwork(i.Network, out _) ||
                i.Provider is not ("Local observation" or Provider) || i.Category is not ("Command and control" or "Malware" or "Cryptomining" or "Malicious endpoint" or "Honeypot activity") ||
                i.First <= 0 || i.Last < i.First || i.Last > now + 300 || i.Expires <= i.Last || i.Expires > i.Last + 7 * 86400 ||
                i.Confidence is < 0 or > 100 || i.Enforce && i.Confidence < 85 || i.Cves is not { Length: <= 32 } ||
                i.Cves.Any(c => c == null || !Regex.IsMatch(c, @"^CVE-[0-9]{4}-[0-9]{4,10}$")))) throw new InvalidDataException();
            local = rows.Select(i => { PublicNetwork(i.Network, out var net); return i with { Network = net.ToString() }; })
                .GroupBy(i => (i.Provider, i.Network)).Select(g => g.OrderByDescending(i => i.Last).First()).ToArray();
            localWrite = info.LastWriteTimeUtc; LocalHealth = "Loaded " + local.Length + " local records";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidDataException)
        { LocalHealth = "Local feed unavailable; retaining unexpired records"; }
    }
    private long nextMigrationAttempt;
    private async Task MigrateDailySchedulesAsync(IServiceProvider services, long now, CancellationToken ct)
    {
        if (now < nextMigrationAttempt) return;
        nextMigrationAttempt = now + 3600;
        await MigrateDailySchedulesAsync(services, ct);
        nextMigrationAttempt = long.MaxValue;
    }

    internal static async Task MigrateDailySchedulesAsync(IServiceProvider services, CancellationToken ct)
    {
        var lists = await services.GetRequiredService<NetworkAddressLists>().ReadAsync(ct);
        foreach (var list in lists.Where(l => l.RefreshDaily && l.Url != null))
            await services.GetRequiredService<NetworkThreatProtection>().SaveListAsync(list, list.Revision, false, null, ct, "Daily");
    }

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(1), clock);
        do
        {
            try
            {
                var current = clock.GetUtcNow().ToUnixTimeSeconds();
                using var scope = scopes.CreateScope();
                var db = scope.ServiceProvider.GetRequiredService<LinuxMadeSaneDbContext>();
                await RefreshLocalAsync(current, db, ct);
                try { await MigrateDailySchedulesAsync(scope.ServiceProvider, current, ct); }
                catch (Exception ex) when (!ct.IsCancellationRequested) { log.LogWarning("Address list schedule migration will retry in one hour ({Type}).", ex.GetType().Name); }
                var hours = Math.Clamp(config.GetValue("ActiveDefence:MirageRefreshHours", 24), 1, 168);
                if (current - snapshot.Checked < (snapshot.Health == "Current" ? hours : 1) * 3600) continue;
                var row = await db.InfrastructureStates.FindAsync([Key], ct);
                if (snapshot.Checked == 0 && row != null) snapshot = JsonSerializer.Deserialize<ThreatFeedSnapshot>(row.Json) ?? ThreatFeedSnapshot.Empty;
                var now = current;
                if (now - snapshot.Checked < (snapshot.Health == "Current" ? hours : 1) * 3600) continue;
                ThreatFeedSnapshot? cached = null;
                if (config.GetValue("ActiveDefence:UsePortalFeedCache", false) && ReadPortalCache is { } read)
                {
                    try { cached = await read(snapshot, ct); }
                    catch (Exception) when (!ct.IsCancellationRequested) { log.LogDebug("Portal feed cache unavailable; checking the provider directly"); }
                }
                var next = cached ?? await RefreshAsync(snapshot, now, ct);
                if (row == null) { row = new() { Key = Key }; db.InfrastructureStates.Add(row); }
                row.Json = JsonSerializer.Serialize(next); row.UpdatedAtUtc = clock.GetUtcNow();
                await db.SaveChangesAsync(ct); snapshot = next;
            }
            catch (Exception ex) when (!ct.IsCancellationRequested) { log.LogWarning("Threat feed cache unavailable ({Type})", ex.GetType().Name); }
        } while (await timer.WaitForNextTickAsync(ct));
    }
}
