// Copyright (c) 2026 LMS Developer. All rights reserved.
// Applicable licence and release scope: see LICENSE.md for details.

// Copyright (c) 2026 LMS Developer. All rights reserved.
using System.Net;
using System.Text.Json;
using LinuxMadeSane.Connect.Protocol.Models;
using LinuxMadeSane.Core.Abstractions;
using LinuxMadeSane.Core.Enums;
using LinuxMadeSane.Core.Models.Vulnerabilities;
using Microsoft.Extensions.Logging;
using LinuxMadeSane.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;

namespace LinuxMadeSane.Infrastructure.Services;

public sealed record ThreatException(string Network, string Reason, DateTimeOffset? Until);
public sealed record NetworkThreatPolicy(bool Attach = false, string Inbound = "Monitor", string Outbound = "Monitor", string Forwarded = "Monitor")
{
    public ThreatException[] Exceptions { get; init; } = [];
    public bool ShareCommunitySources { get; init; }
    public bool AllowPortalPolicies { get; init; }
}
public sealed record NetworkObservation(string Health, DefenceNetworkEvidence[] Events);
public sealed class NetworkThreatProtection(LinuxMadeSaneDbContext db, LocalUfwFirewallService firewall,
    ITrustedNetworkStore trusted, NetworkThreatFeed feeds, IConfiguration config, TimeProvider clock, IVulnerabilityScanner? scanner=null, ILogger<NetworkThreatProtection>? logger=null, NetworkAddressLists? addressLists=null, AddressListSchedules? schedules=null, LmsInterfaceAccess? interfaceAccess=null)
{
    private const string Key = "defence:network:policy";
    internal const string Status = "defence:network:health";
    internal static readonly SemaphoreSlim Changes = new(1, 1);
    public async Task<NetworkThreatPolicy> PolicyAsync(CancellationToken ct)
    {
        var json = await db.InfrastructureStates.AsNoTracking().Where(s => s.Key == Key).Select(s => s.Json).SingleOrDefaultAsync(ct);
        return json == null ? new() : JsonSerializer.Deserialize<NetworkThreatPolicy>(json) ?? new();
    }
    public Task SetPortalModeAsync(string direction, string mode, CancellationToken ct) =>
        SaveAsync(new(), null, ct, direction, mode);

    public Task EnableHooksAsync(string? operatorIp,CancellationToken ct) => SaveAsync(new(),operatorIp,ct,enableHooks:true);

    public async Task SaveAsync(NetworkThreatPolicy policy, string? operatorIp, CancellationToken ct, string? portalDirection = null, string? portalMode = null, bool enableHooks=false)
    {
        if (new[] { policy.Inbound, policy.Outbound, policy.Forwarded }.Any(m => m is not ("Monitor" or "Block" or "Disabled"))
            || policy.Exceptions is not { Length: <= 64 } || policy.Exceptions.Any(e => e == null || !TryRange(e.Network, out _) || string.IsNullOrWhiteSpace(e.Reason) || e.Reason.Length > 160 || e.Reason.Any(char.IsControl)))
            throw new InvalidOperationException("Choose a policy for each direction and enter a valid range and reason for each exception.");
        if (!policy.Attach && new[] { policy.Inbound, policy.Outbound, policy.Forwarded }.Contains("Block")) throw new InvalidOperationException("Enable kernel rules to block traffic.");
        await Changes.WaitAsync(ct);
        try
        {
            var old = await PolicyAsync(ct);
            if (enableHooks) policy = old with {Attach=true};
            if (portalDirection != null)
            {
                if (!old.AllowPortalPolicies) throw new InvalidOperationException("Local administrator approval is required for Portal policies.");
                if (portalMode is not ("Monitor" or "Disabled" or "Block")) throw new InvalidOperationException("Unknown mode.");
                if (!old.Attach && portalMode == "Block") throw new InvalidOperationException("Enable firewall hooks on this machine first.");
                policy = portalDirection switch
                {
                    "Inbound" => old with { Inbound = portalMode },
                    "Outbound" => old with { Outbound = portalMode },
                    "Forwarded" => old with { Forwarded = portalMode },
                    _ => throw new InvalidOperationException("Unknown direction.")
                };
            }
            var indicators = Indicators();
            if (policy.Attach || old.Attach) await ApplyAsync(policy, indicators, operatorIp, ct);
            try
            {
                var json = JsonSerializer.Serialize(policy); var now = clock.GetUtcNow();
                await db.Database.ExecuteSqlInterpolatedAsync($"INSERT INTO infrastructure_state (Key,Json,UpdatedAtUtc) VALUES ({Key},{json},{now}) ON CONFLICT(Key) DO UPDATE SET Json=excluded.Json,UpdatedAtUtc=excluded.UpdatedAtUtc", ct);
            }
            catch
            {
                if (policy.Attach || old.Attach) await ApplyAsync(old, indicators, operatorIp, CancellationToken.None);
                throw;
            }
        }
        finally { Changes.Release(); }
    }
    public sealed record ListMatch(long Time,string Alias,string Direction,string Action,string Source,string Destination,string Protocol,int Port);
    public async Task<ListMatch[]> ListActivityAsync(CancellationToken ct) =>
        JsonSerializer.Deserialize<ListMatch[]>(await firewall.NetworkThreatAsync("list-log",new {},ct),JsonSerializerOptions.Web) ?? [];

    public async Task SaveListAsync(NetworkAddressList input, Guid expected, bool delete, string? operatorIp, CancellationToken ct, string? refreshSchedule = null, bool refreshSources = false,
        IPAddress? localAddress = null, IPAddress? socketAddress = null)
    {
        if (addressLists == null || !NetworkAliasName.Valid(input.Name) ||
            new[]{input.Inbound,input.Outbound,input.Forwarded}.Any(m=>m is not ("Off" or "Allow" or "Block" or "Log")))
            throw new InvalidOperationException("Use a lowercase alias beginning with a letter and select a valid traffic action.");
        if (!delete) input = await addressLists.PrepareAsync(input, expected, refreshSources, ct);
        await Changes.WaitAsync(ct);
        try
        {
            var old = await addressLists.ReadAsync(ct);
            var existing = old.SingleOrDefault(l => l.Name == input.Name);
            if ((existing?.Revision ?? Guid.Empty) != expected)
                throw new InvalidOperationException("This list changed. Reload it before saving.");
            if (delete && (await LmsInterfaceAccess.ReadRulesAsync(db, ct)).Any(r => r.Allow.Contains(input.Name) || r.Block.Contains(input.Name)))
                throw new InvalidOperationException("Remove this list from LMS interface access before deleting it.");
            if (delete && (await db.EdgeGatewayRoutes.AsNoTracking().Select(r=>r.AllowKnownIps).ToListAsync(ct))
                .Any(raw=>LinuxMadeSane.Application.Services.EdgeGateway.EdgeGatewayRouteValidator.SplitList(raw)
                    .Any(key=>key == "@"+input.Name || key == "!@"+input.Name)))
                throw new InvalidOperationException("Remove this list from its Edge Gateway routes before deleting it.");
            var currentTask = existing?.ScheduleId;
            var removeTask = delete || !input.HasSource || refreshSchedule == "Manual";
            var scheduleId = removeTask ? null : currentTask;
            ScheduledTaskScheduleMode? mode = null;
            if (!removeTask && refreshSchedule != null)
            {
                mode = refreshSchedule switch {
                    "Hourly" => ScheduledTaskScheduleMode.Hourly,
                    "Daily" => ScheduledTaskScheduleMode.Daily,
                    "Weekly" => ScheduledTaskScheduleMode.Weekly,
                    "Monthly" => ScheduledTaskScheduleMode.Monthly,
                    _ => throw new InvalidOperationException("Choose a refresh schedule of one hour or longer.")
                };
                scheduleId ??= Guid.NewGuid();
            }
            var next = old.Where(l=>l.Name != input.Name).ToList();
            if (!delete)
            {
                var entries = NetworkAddressLists.Parse(string.Join("\n",input.Addresses), false);
                var imported = NetworkAddressLists.Parse(string.Join("\n",input.Imported), true);
                if (entries.Length + imported.Length + input.GeographicNetworks.Length == 0) throw new InvalidOperationException("Add an address, choose a country or continent, or import a list first.");
                next.Add(input with { Addresses=entries, Imported=imported, Revision=Guid.NewGuid(),
                    ScheduleId=scheduleId, RefreshDaily=existing?.RefreshDaily == true && !removeTask && refreshSchedule == null });
            }
            if (next.Count>32 || next.Sum(l=>l.Addresses.Length+l.Imported.Length+l.GeographicNetworks.Length)>65536)
                throw new InvalidOperationException("This machine supports 32 lists and 65,536 total entries. Reduce the selection. No changes were applied.");
            var policy = await PolicyAsync(ct);
            var ordered = next.OrderBy(l=>l.Name).ToArray();
            if (interfaceAccess != null && localAddress != null && socketAddress != null)
                await interfaceAccess.VerifyListEditLockedAsync(input.Name, ordered, localAddress, socketAddress, ct);
            if (policy.Attach) await ApplyAsync(policy,Indicators(),operatorIp,ct,ordered);
            var taskToChange = removeTask ? currentTask : mode.HasValue ? scheduleId : null;
            try
            {
                if (taskToChange is Guid id)
                {
                    if (schedules == null) throw new InvalidOperationException("The scheduler is unavailable.");
                    await schedules.SaveWithListAsync(id, input.Name, mode, addressLists, ordered, ct);
                }
                else await addressLists.WriteAsync(ordered,ct);
            }
            catch {
                if (policy.Attach) await ApplyAsync(policy,Indicators(),operatorIp,CancellationToken.None,old);
                throw;
            }
            interfaceAccess?.Invalidate();
            logger?.LogInformation("Network address list {Name} {Action}",input.Name,delete?"removed":"saved");
        }
        finally { Changes.Release(); }
    }

    internal static bool TryRange(string? value, out IPNetwork net)
    {
        net = default;
        if (string.IsNullOrWhiteSpace(value) || value.Length > 54 || value.Contains('%')) return false;
        if (IPAddress.TryParse(value, out var ip)) return IPNetwork.TryParse(ip + "/" + (ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork ? "32" : "128"), out net);
        return IPNetwork.TryParse(value, out net);
    }
    private ThreatIndicator[] Indicators() => feeds.Active(clock.GetUtcNow().ToUnixTimeSeconds());
    private static Dictionary<string, string> Modes(NetworkThreatPolicy p) => new() { { "Inbound", p.Inbound }, { "Outbound", p.Outbound }, { "Forwarded", p.Forwarded } };
    private static object[][] Entries(ThreatIndicator[] indicators) => indicators.Select(i => new object[] { i.Network, i.Expires, i.Enforce }).ToArray();
    private async Task ApplyAsync(NetworkThreatPolicy policy, ThreatIndicator[] indicators, string? operatorIp, CancellationToken ct, NetworkAddressList[]? suppliedLists=null)
    {
        var lists = suppliedLists ?? (addressLists == null ? [] : await addressLists.ReadAsync(ct));
        var blocked = policy.Attach && (lists.Any(l=>l.Blocks) || new[] { policy.Inbound, policy.Outbound, policy.Forwarded }.Contains("Block"));
        var management = new List<string>(); var ports = new HashSet<int>();
        if (blocked)
        {
            management.AddRange((await trusted.ListAsync(ct)).Where(n => n.IsEnabled && n.IsTrustedAccessEnabled).Select(n => n.AddressOrCidr));
            management.AddRange(config.GetSection("ActiveDefence:NetworkManagementRanges").Get<string[]>() ?? []);
            // The durable recovery path must survive the end of the current browser session.
            if (management.Count == 0 || management.Any(n => !TryRange(n, out _)))
                throw new InvalidOperationException("Configure a trusted management network or NetworkManagementRanges before enabling blocking.");
            if (IPAddress.TryParse(operatorIp, out var source) && !management.Any(m => TryRange(m, out var net) && net.Contains(source)))
                throw new InvalidOperationException("Include your current management address in a trusted recovery range first.");
            var portalUrl = await db.PortalConnectionSettings.AsNoTracking().Where(s => s.IsEnabled).Select(s => s.PortalBaseUrl).FirstOrDefaultAsync(ct);
            if (!string.IsNullOrEmpty(portalUrl) && Uri.TryCreate(portalUrl, UriKind.Absolute, out var portal))
            {
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
                deadline.CancelAfter(TimeSpan.FromSeconds(4));
                try
                {
                    var addresses = await Dns.GetHostAddressesAsync(portal.DnsSafeHost, deadline.Token);
                    if (addresses.Length == 0) throw new InvalidOperationException("Cannot verify the Portal management address.");
                    management.AddRange(addresses.Select(a => a.ToString()));
                }
                catch (Exception) when (!ct.IsCancellationRequested) { throw new InvalidOperationException("Cannot verify the Portal management address. Blocking was not refreshed."); }
            }
            foreach (var port in await db.EdgeGatewayRoutes.AsNoTracking().Where(r => r.Enabled).Select(r => r.TargetPort).Distinct().ToListAsync(ct)) ports.Add(port);
            foreach (var port in config.GetSection("ActiveDefence:NetworkManagementPorts").Get<int[]>() ?? []) ports.Add(port);
            foreach (var url in (config["URLS"] ?? config["ASPNETCORE_URLS"] ?? "").Split(';').Concat(config.GetSection("Server:Urls").Get<string[]>() ?? [])
                .Concat(config.GetSection("Kestrel:Endpoints").GetChildren().Select(s => s["Url"] ?? "")))
                if (Uri.TryCreate(url.Replace("://*:", "://localhost:").Replace("://+:", "://localhost:"), UriKind.Absolute, out var endpoint) && endpoint.Port > 0) ports.Add(endpoint.Port);
            if (config.GetValue<int?>("Setup:HttpsPort") is int setupPort) ports.Add(setupPort);
        }
        var exemptions = policy.Exceptions.Where(e => e.Until == null || e.Until > clock.GetUtcNow()).Select(e => e.Network);
        await firewall.NetworkThreatAsync("apply", new { policy = Modes(policy), attach = policy.Attach, entries = Entries(indicators), management, exceptions = exemptions, ports, aliases = lists.Where(l=>l.HasRules).Select(l=>new {name=l.Name,entries=l.Members,Inbound=l.Inbound,Outbound=l.Outbound,Forwarded=l.Forwarded}) }, ct);
    }
    public async Task<(NetworkObservation Observation, DefenceSignal[] Signals)> ObserveAsync(long start, bool latest, CancellationToken ct)
    {
        var indicators = Indicators();
        await Changes.WaitAsync(ct);
        try
        {
            var policy = await PolicyAsync(ct);
            if (policy.Attach && latest) await ApplyAsync(policy, indicators, null, ct);
            if (Modes(policy).Values.All(m => m == "Disabled")) return (new("Disabled", []), []);
            if (!policy.Attach && !latest) return (new("Historical passive coverage unavailable", []), []);
            if (indicators.Length == 0) return (new("No current indicators", []), []);
            var reply = await firewall.NetworkThreatAsync("observe", new { start, attach = policy.Attach, policy = Modes(policy), entries = Entries(indicators) }, ct);
            var observed = JsonSerializer.Deserialize<NetworkObservation>(reply, JsonSerializerOptions.Web) ?? throw new InvalidDataException();
            if (observed.Events.Length > 96) throw new InvalidDataException();
            var now = clock.GetUtcNow().ToUnixTimeSeconds();
            var lookup = indicators.Select(i => (Net: IPNetwork.Parse(i.Network), Item: i)).ToArray();
            var events = new List<DefenceNetworkEvidence>();
            foreach (var e in observed.Events)
            {
                if (!IPAddress.TryParse(e.Peer, out var ip)) continue;
                var matches = lookup.Where(x => x.Item.Expires > now && x.Net.Contains(ip)).Select(x => x.Item).OrderByDescending(x => x.Confidence).ToArray();
                if (matches.Length == 0) continue;
                var origins = matches.Select(i => i.Provider).Distinct().Order().ToArray();
                var best = matches[0];
                var enriched = e with { Attribution = string.Join(", ", origins), Category = best.Category, Confidence = Math.Min(100, best.Confidence + 5 * (origins.Length - 1)), Cves = matches.SelectMany(i => i.Cves).Distinct().Take(32).ToArray() };
                if (enriched.Valid()) events.Add(enriched);
            }
            if(scanner!=null && events.Any(e=>e.Direction=="Inbound" && e.Cves.Length>0))
            {
                try
                {
                    var assessment=await scanner.GetStatusAsync(ct);
                    if(!assessment.Stale && assessment.Latest is {} last && await scanner.GetReportAsync(last.ScanId,ct) is {} report)
                        events=events.Select(e=>Correlate(e,report)).ToList();
                }
                catch(Exception ex) when(!ct.IsCancellationRequested){logger?.LogWarning("Network CVE correlation unavailable ({Type})",ex.GetType().Name);}
            }
            // Persistence across distinct minutes is independent of packet sampling rate.
            var possible = events.Where(e => e.Direction == "Outbound" && e.Confidence >= 85 && e.Category != "Honeypot activity").Select(e => e.Peer).Distinct().ToArray();
            var persistent = new HashSet<string>();
            if (possible.Length > 0)
            {
                var earliest = "defence:traffic:" + (start - 600).ToString("D12");
                var before = "defence:traffic:" + start.ToString("D12");
                var candidates = JsonSerializer.Serialize(possible);
                var recurring = await db.Database.SqlQuery<string>($"""
                    SELECT j.value->>'Peer' AS Value FROM infrastructure_state s,json_each(s.Json) j
                    WHERE s.Key>={earliest} AND s.Key<{before} AND j.value->>'Direction'='Outbound'
                    AND j.value->>'Peer' IN (SELECT value FROM json_each({candidates}))
                    AND CAST(j.value->>'Confidence' AS INTEGER)>=85
                    GROUP BY j.value->>'Peer' HAVING COUNT(DISTINCT s.Key)>=2
                    """).ToArrayAsync(ct);
                persistent = recurring.ToHashSet();
            }
            events = events.Select(e => e with { Persistent = persistent.Contains(e.Peer) && e.Direction == "Outbound" }).ToList();
            var signals = events.GroupBy(e => (Kind: Kind(e), e.Peer)).Select(g => new DefenceSignal(g.Key.Kind, g.Key.Peer, Math.Min(513, g.Sum(e => e.Count))) { Network = g.First() }).ToArray();
            return (observed with { Events = events.ToArray() }, signals);
        }
        finally { Changes.Release(); }
    }
    internal static DefenceNetworkEvidence Correlate(DefenceNetworkEvidence e,VulnerabilityReport report)
    {
        if(e.Direction!="Inbound" || e.Cves.Length==0 || report.Actions?.Usage is not {} usage)return e;
        var exposed=usage.Packages.Where(p=>p.DirectListeners.Any(l=>l.StartsWith(e.Protocol+" ",StringComparison.OrdinalIgnoreCase)
            && l.EndsWith(":"+e.DestinationPort,StringComparison.Ordinal))).Select(p=>p.Package).ToHashSet();
        var identifiers=report.Findings.Where(f=>f.Assessment==VulnerabilityAssessment.Confirmed && exposed.Contains(f.Package) && e.Cves.Contains(f.Id))
            .Select(f=>f.Id).Distinct().ToArray();
        return e with {ExposedCves=identifiers};
    }
    internal static string Kind(DefenceNetworkEvidence e) => e.IncidentKind;
}
