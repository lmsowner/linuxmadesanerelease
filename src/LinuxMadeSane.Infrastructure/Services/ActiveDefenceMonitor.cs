// Copyright (c) 2026 LMS Developer. All rights reserved.
// Applicable licence and release scope: see LICENSE.md for details.

// Copyright (c) 2026 LMS Developer. All rights reserved.
using Notice = LinuxMadeSane.Infrastructure.Services.Notifications.Activity;
using NotificationEvents = LinuxMadeSane.Infrastructure.Services.Notifications.NotificationEvents;
using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using LinuxMadeSane.Connect.Protocol.Models;
using LinuxMadeSane.Core.Abstractions;
using LinuxMadeSane.Core.Models.RdpOptimizer;
using LinuxMadeSane.Infrastructure.Persistence;
using LinuxMadeSane.Infrastructure.Persistence.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace LinuxMadeSane.Infrastructure.Services;

public sealed class ActiveDefenceMonitor(IServiceScopeFactory scopes, IConfiguration config, TimeProvider clock,
    ActiveDefenceMonitoring monitoring, ILogger<ActiveDefenceMonitor> log,
    NotificationEvents? notices = null) : BackgroundService
{
    private const int MaxJournalRows = 4096;
    private long lastAttemptedEnd;
    private const string Prefix = "defence:minute:";
    private const string Status = "defence:status";
    private static string Key(long minute) => Prefix + minute.ToString("D12", CultureInfo.InvariantCulture);
    private static readonly Regex Ssh = new(@"^(?<failed>Failed (?<method>password|publickey|keyboard-interactive(?:/pam)?|hostbased|none) for (?<invalid>invalid user )?(?<attempted>[^\s]{1,128})|Accepted (?:password|publickey|keyboard-interactive(?:/pam)?) for (?<account>[a-zA-Z0-9_][a-zA-Z0-9_.-]{0,31})) from (?<ip>[a-fA-F0-9:.]{2,45}) port (?<port>[0-9]{1,5})(?: ssh2(?:[ :]|$)|$)", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
    private static readonly Regex Jail = new(@"\[sshd\] (?<action>Ban|Unban) (?<ip>[a-fA-F0-9:.]{2,45})$", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    public static DefenceSshAttempt[] ReadSshAttempts(DefenceSshQuery query,string journal) =>
        Collect(query.Minute,journal,2,512,[]).Signals.FirstOrDefault(s=>s.Source==query.Source && s.Kind is "ssh-failures" or "ssh-attempt")?.Attempts ?? [];

    internal static DefenceMinute Collect(long start, string journal, int threshold, int distributed, HashSet<string> suppressed, IReadOnlySet<string>? privileged = null, string[]? expectedAdminNetworks = null, bool includeApprovalBlocks = true)
    {
        var counts = new Dictionary<(string Kind,string Source),int>();
        var accounts = new Dictionary<(string,string),string>();
        var attempts=new Dictionary<(string Source,string? Name,string Method,bool Invalid),DefenceSshAttempt>();
        int rows = 0, relevant = 0;
        bool limited = false;
        foreach (var line in journal.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            if (++rows > MaxJournalRows) { limited = true; break; }
            if (line.Length > 12000 || !line.StartsWith('{')) { limited = true; continue; }
            try
            {
                using var entry = JsonDocument.Parse(line);
                var row = entry.RootElement;
                string? Field(string key) => row.ValueKind == JsonValueKind.Object && row.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
                if (!long.TryParse(Field("__REALTIME_TIMESTAMP"), out var micros) || micros / 1000000 < start || micros / 1000000 >= start + 60) continue;
                var comm = Field("_COMM");
                var kernel = includeApprovalBlocks && Field("_TRANSPORT") == "kernel";
                if (comm is not ("sshd" or "sshd-auth" or "sshd-session" or "sudo" or "fail2ban-server") &&
                    !kernel && !(Field("_UID") == "0" && Field("SYSLOG_IDENTIFIER") == "lms-active-defence")) continue;
                var msg = Field("MESSAGE");
                if (kernel && msg?.StartsWith("LMS-SSH-APPROVAL ", StringComparison.Ordinal) != true) continue;
                if (++relevant > 512) { limited = true; break; }
                if (msg == null || msg.Length > 4096) { limited = true; continue; }
                string kind, source = "";
                if (comm is "sshd" or "sshd-session" or "sshd-auth" or "fail2ban-server")
                {
                    // Use kernel-maintained identity fields; syslog tags and usernames are caller controlled.
                    if (Field("_UID") != "0") continue;
                    var jail = comm == "fail2ban-server";
                    var match = (jail ? Jail : Ssh).Match(msg);
                    if (!match.Success || !IPAddress.TryParse(match.Groups["ip"].Value,out var ip)) continue;
                    source = (ip.IsIPv4MappedToIPv6 ? ip.MapToIPv4() : ip).ToString();
                    if (suppressed.Contains(source)) continue;
                    var accepted = match.Groups["account"].Value;
                    if (jail) kind = match.Groups["action"].Value == "Ban" ? "jail-ban" : "jail-unban";
                    else if (accepted.Length == 0)
                    {
                        kind = "ssh-failures";
                        var name=match.Groups["attempted"].Value;
                        var method=match.Groups["method"].Value.Split('/')[0];
                        var invalid=match.Groups["invalid"].Success;
                        var port=int.Parse(match.Groups["port"].Value,CultureInfo.InvariantCulture);
                        if(port is >=1 and <=65535)
                        {
                            var attemptKey=(source,DefenceSshAttempt.SafeName(name)?name:null,method,invalid);
                            var time=micros/1000000;
                            if(attempts.TryGetValue(attemptKey,out var prior))
                                attempts[attemptKey]=prior with {First=Math.Min(prior.First,time),Last=Math.Max(prior.Last,time),
                                    LastSourcePort=time>=prior.Last?port:prior.LastSourcePort,Count=prior.Count+1};
                            else attempts[attemptKey]=new(attemptKey.Item2,method,invalid,time,time,port,1);
                        }
                    }
                    else
                    {
                        if (expectedAdminNetworks is not { Length: > 0 } ||
                            (accepted != "root" && privileged?.Contains(accepted) != true) ||
                            expectedAdminNetworks.Any(n => LinuxMadeSane.Application.Services.TrustedNetworkMatcher.ContainsAddress(n,ip))) continue;
                        kind = "unexpected-admin-login";
                        accounts.TryAdd((kind,source),accepted);
                    }
                }
                else if (kernel)
                {
                    var raw = msg.Split(' ').FirstOrDefault(field=>field.StartsWith("SRC=",StringComparison.Ordinal));
                    if (raw == null || !IPAddress.TryParse(raw[4..],out var peer) || suppressed.Contains(peer.ToString())) continue;
                    kind = "ssh-approval-required";
                    source = peer.ToString();
                }
                else if (comm == "sudo" && Field("_EXE") == "/usr/bin/sudo" && msg.StartsWith("pam_unix(sudo:auth): authentication failure;", StringComparison.Ordinal))
                    kind = "sudo-denied";
                else if (Field("_UID") == "0" && Field("SYSLOG_IDENTIFIER") == "lms-active-defence")
                {
                    if (msg.StartsWith("Verified ",StringComparison.Ordinal)) kind = "containment-applied";
                    else if (msg.StartsWith("Removed LMSDefence-",StringComparison.Ordinal)) kind = "containment-released";
                    else if (msg.StartsWith("Confirmed lockdown ",StringComparison.Ordinal)) kind = "lockdown-confirmed";
                    else if (msg.StartsWith("Containment request failed:",StringComparison.Ordinal) || msg.StartsWith("Recovery pending ",StringComparison.Ordinal)) kind = "containment-declined";
                    else continue;
                }
                else continue;
                var key = (kind,source);
                counts[key] = counts.GetValueOrDefault(key) + 1;
            }
            catch (JsonException) { limited = true; }
        }
        var failures = counts.Where(p => p.Key.Kind == "ssh-failures").ToArray();
        if (failures.Length >= distributed && failures.Sum(p=>p.Value) >= threshold)
            counts[("distributed-ssh","")] = failures.Length;
        var bySource=attempts.GroupBy(x=>x.Key.Source).ToDictionary(g=>g.Key,g=>g.Select(x=>x.Value).OrderByDescending(x=>x.Count).ThenByDescending(x=>x.Last).Take(8).ToArray());
        var signals = counts.Where(p => p.Key.Kind != "sudo-denied" || p.Value >= threshold)
            .Select(p => new DefenceSignal(p.Key.Kind == "ssh-failures" && p.Value < threshold ? "ssh-attempt" : p.Key.Kind,p.Key.Source,p.Value) {Account=accounts.GetValueOrDefault(p.Key),Attempts=p.Key.Kind=="ssh-failures"?bySource.GetValueOrDefault(p.Key.Source):null})
            .OrderByDescending(s=>s.Kind=="distributed-ssh").ThenBy(s=>s.Kind=="ssh-attempt").ThenByDescending(s=>s.Count).ThenBy(s=>s.Source,StringComparer.Ordinal).ToArray();
        return new(start,limited || signals.Length > 24,signals.Take(24).ToArray());
    }

    public static async Task<DefenceBatch> ReadAsync(LinuxMadeSaneDbContext db, long after, bool newest, CancellationToken ct)
    {
        var json = await db.InfrastructureStates.AsNoTracking().Where(s=>s.Key==Status).Select(s=>s.Json).SingleOrDefaultAsync(ct);
        var state = json == null ? new DefenceBatch(0,"Starting",[]) : JsonSerializer.Deserialize<DefenceBatch>(json)!;
        // Apply the display limit after skipping evidence-only minutes, otherwise a busy
        // SSH journal can push a real incident out of the local feed.
        var states = newest ? db.InfrastructureStates.FromSqlInterpolated($"""
            SELECT state.* FROM infrastructure_state AS state
            WHERE state.Key LIKE 'defence:minute:%' AND
                EXISTS (
                    SELECT 1 FROM json_each(state.Json,'$.Signals') s
                    WHERE COALESCE(json_extract(s.value,'$.Risk'),json_extract(s.value,'$.Kind'))
                        IN (SELECT value FROM json_each({JsonSerializer.Serialize(DefenceSignal.IncidentKinds)})))
            """) : db.InfrastructureStates;
        var query = states.AsNoTracking().Where(s=>s.Key.StartsWith(Prefix) && string.Compare(s.Key,Key(after))>0);
        var rows = await (newest ? query.OrderByDescending(s=>s.Key) : query.OrderBy(s=>s.Key))
            .Take(newest ? 120 : 6).Select(s=>s.Json).ToArrayAsync(ct);
        // Keep minute boundaries for paginated connector reads, even when every legacy signal is hidden.
        var minutes = rows.Select(json => JsonSerializer.Deserialize<DefenceMinute>(json)!)
            .Select(m => m with { Signals = m.Signals.Where(s => s.NeedsReview || !newest && (s.IsCorrelationOnly || s.IsActionHistory)).ToArray() });
        return state with { Minutes = minutes.ToArray() };
    }

    public static string ReviewKey(DefenceSignal signal) => $"defence:review:{signal.IncidentKind}:{signal.Source}";

    public static async Task ResolveAsync(LinuxMadeSaneDbContext db,DefenceSignal signal,long start,CancellationToken ct)
    {
        if (!signal.Valid() || !signal.NeedsReview) throw new ArgumentException("Invalid observation");
        var record=await db.InfrastructureStates.AsNoTracking().SingleOrDefaultAsync(s=>s.Key==Key(start),ct);
        if (record==null || !JsonSerializer.Deserialize<DefenceMinute>(record.Json)!.Signals.Any(s=>s.IncidentKind==signal.IncidentKind && s.Source==signal.Source))
            throw new InvalidOperationException("The observation has expired.");
        var key=ReviewKey(signal);
        var now=DateTimeOffset.UtcNow;
        var watermark=JsonSerializer.Serialize(start);
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO infrastructure_state (Key,Json,UpdatedAtUtc) VALUES ({key},{watermark},{now})
            ON CONFLICT(Key) DO UPDATE SET Json=excluded.Json,UpdatedAtUtc=excluded.UpdatedAtUtc
            WHERE CAST(excluded.Json AS INTEGER)>CAST(Json AS INTEGER)
            """,ct);
    }

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        if (!OperatingSystem.IsLinux()) return;
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(15),clock);
        while (await timer.WaitForNextTickAsync(ct))
        {
            try { await monitoring.RunIfEnabledAsync(TickAsync, ct); }
            catch (Exception ex) when (!ct.IsCancellationRequested) { log.LogWarning("Active Defence observation failed ({Error})",ex.GetType().Name); }
        }
    }

    private static HashSet<string> PrivilegedAccounts()
    {
        var users=new HashSet<string>(StringComparer.Ordinal) { "root" };
        var groups=new HashSet<string> { "0" };
        foreach (var line in File.ReadLines("/etc/group").Take(4096))
        {
            var fields=line.Split(':');
            if (fields.Length!=4 || (fields[0] is not ("sudo" or "wheel" or "admin") && fields[2]!="0")) continue;
            groups.Add(fields[2]);
            users.UnionWith(fields[3].Split(',',StringSplitOptions.RemoveEmptyEntries));
        }
        foreach(var line in File.ReadLines("/etc/passwd").Take(4096))
        {
            var fields=line.Split(':');
            if(fields.Length==7 && (fields[2]=="0" || groups.Contains(fields[3]))) users.Add(fields[0]);
        }
        return users;
    }

    // A filtered reverse lookup can walk the entire archive looking for a rare match.
    // Seek once by time and read forwards. Filter the bounded system entries in Collect.
    // Both the deadline and the non-blocking lock must cover the privileged reader:
    // cancelling the unprivileged sudo client alone can leave journalctl running.
    public static LinuxCommandRequest JournalWindow(long start) => new("/usr/bin/flock",
        ["--nonblock", "/run/linux-made-sane-defence-journal.lock",
         "/usr/bin/timeout", "--kill-after=1s", "3s", "/usr/bin/journalctl",
         "--system", "--no-pager", "--output=json",
         "--output-fields=_COMM,_UID,_EXE,_TRANSPORT,SYSLOG_IDENTIFIER,MESSAGE",
         "--since=@" + start.ToString(CultureInfo.InvariantCulture),
         "--until=@" + (start + 60).ToString(CultureInfo.InvariantCulture),
         "--lines=+" + (MaxJournalRows + 1).ToString(CultureInfo.InvariantCulture)],
        true, TimeSpan.FromSeconds(6), "Observe local authentication events")
        { OutputTailCharacters = 1024 * 1024 };

    internal static long? NextWindow(long now, long observedThrough, long attemptedThrough)
    {
        var end = (now - 2) / 60 * 60;
        return Math.Max(observedThrough, attemptedThrough) >= end ? null : end - 60;
    }

    private async Task TickAsync(CancellationToken ct)
    {
        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LinuxMadeSaneDbContext>();
        var now = clock.GetUtcNow().ToUnixTimeSeconds();
        var status = await db.InfrastructureStates.FindAsync([Status],ct);
        var last = status == null ? 0 : JsonSerializer.Deserialize<DefenceBatch>(status.Json)!.ObservedThrough;
        // Do not replay an hour of stale windows after a restart or retry a failed
        // observation every 15 seconds. Record any gaps as limited coverage.
        if (NextWindow(now, last, lastAttemptedEnd) is not long start) return;
        var end = start + 60;
        lastAttemptedEnd = end;
        var runner = scope.ServiceProvider.GetRequiredService<ILinuxCommandRunner>();
        var result = await runner.RunAsync(JournalWindow(start), false, ct);
        ct.ThrowIfCancellationRequested();
        if (!monitoring.Enabled) return;
        var health = "Journal unavailable";
        var current = new DefenceMinute(start, true, []);
        var networkEvents = 0;
        if (result.ExitCode == 0 && string.IsNullOrWhiteSpace(result.StandardError))
        {
            var suppressed = config.GetSection("ActiveDefence:SuppressedSources").Get<string[]>() ?? [];
            var expectedNetworks = config.GetSection("ActiveDefence:ExpectedPrivilegedSources").Get<string[]>();
            var minute = Collect(start,result.StandardOutput,Math.Clamp(config.GetValue("ActiveDefence:FailureThreshold",5),2,500),
                Math.Clamp(config.GetValue("ActiveDefence:DistributedSources",5),2,500),suppressed.ToHashSet(),expectedNetworks is { Length: > 0 } ? PrivilegedAccounts() : null,expectedNetworks,
                includeApprovalBlocks: File.Exists("/var/lib/lms-active-defence/actions.json"));
            if (start % 300 == 0)
                minute = await ActiveDefenceBaseline.ObserveAsync(db, runner, minute, ct);
            if (last != 0 && last != start) minute = minute with {Limited=true};
            current = minute;
            health = minute.Limited ? "Limited coverage" : "Monitoring";
        }
        try
        {
            var protection=scope.ServiceProvider.GetRequiredService<NetworkThreatProtection>();
            var (observation,signals)=await protection.ObserveAsync(start,true,ct);
            var record=await db.InfrastructureStates.FindAsync([NetworkThreatProtection.Status],ct);
            if(record==null) {record=new(){Key=NetworkThreatProtection.Status};db.InfrastructureStates.Add(record);}
            record.UpdatedAtUtc=clock.GetUtcNow(); record.Json=JsonSerializer.Serialize(observation.Health);
            networkEvents = observation.Events.Length;
            if(observation.Events.Length>0)
            {
                var key="defence:traffic:"+start.ToString("D12",CultureInfo.InvariantCulture);
                db.InfrastructureStates.Add(new(){Key=key,Json=JsonSerializer.Serialize(observation.Events),UpdatedAtUtc=clock.GetUtcNow()});
            }
            var combined=current.Signals.Concat(signals).OrderByDescending(s=>s.Severity=="Critical").ThenByDescending(s=>s.Severity=="High").ThenByDescending(s=>s.NeedsReview).ToArray();
            current=current with { Signals=combined.Take(24).ToArray(),Limited=current.Limited || combined.Length>24 };
        }
        catch(Exception ex) when(!ct.IsCancellationRequested)
        {
            var value=JsonSerializer.Serialize("Network observation unavailable: "+(ex is InvalidOperationException ? ex.Message : ex.GetType().Name));
            var stamp=clock.GetUtcNow();
            await db.Database.ExecuteSqlInterpolatedAsync($"INSERT INTO infrastructure_state (Key,Json,UpdatedAtUtc) VALUES ({NetworkThreatProtection.Status},{value},{stamp}) ON CONFLICT(Key) DO UPDATE SET Json=excluded.Json,UpdatedAtUtc=excluded.UpdatedAtUtc",ct);
        }
        if (current.Limited && health == "Monitoring") health = "Limited coverage";
        if(current.Signals.Length>0 || current.Limited)
            db.InfrastructureStates.Add(new(){Key=Key(start),Json=JsonSerializer.Serialize(current),UpdatedAtUtc=clock.GetUtcNow()});
        if (status == null) { status = new(){Key=Status}; db.InfrastructureStates.Add(status); }
        status.Json = JsonSerializer.Serialize(new DefenceBatch(end,health,[]));
        status.UpdatedAtUtc = clock.GetUtcNow();
        await db.SaveChangesAsync(ct);
        var cutoff = Key(end - Math.Clamp(config.GetValue("ActiveDefence:RetentionDays",7),1,30)*86400L);
        await db.InfrastructureStates.Where(s=>s.Key.StartsWith(Prefix) && string.Compare(s.Key,cutoff)<0).ExecuteDeleteAsync(ct);
        var trafficCutoff=cutoff.Replace("defence:minute:","defence:traffic:");
        await db.InfrastructureStates.Where(s=>s.Key.StartsWith("defence:traffic:") && string.Compare(s.Key,trafficCutoff)<0).ExecuteDeleteAsync(ct);
        if (start % 900 == 0)
        {
            var budget=Math.Clamp(config.GetValue("ActiveDefence:NetworkHistoryMiB",32),4,256)*1024L*1024;
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                DELETE FROM infrastructure_state WHERE Key IN (
                    SELECT Key FROM (SELECT Key,SUM(length(CAST(Json AS BLOB))) OVER (ORDER BY Key DESC) AS Bytes
                    FROM infrastructure_state WHERE Key BETWEEN 'defence:traffic:' AND 'defence:traffic:9') WHERE Bytes>{budget})
                """,ct);
        }
        if (start % 3600 == 0)
            await db.Database.ExecuteSqlInterpolatedAsync($"DELETE FROM infrastructure_state WHERE Key LIKE 'defence:review:%' AND julianday(UpdatedAtUtc)<julianday({clock.GetUtcNow().AddDays(-30)})",ct);
        ct.ThrowIfCancellationRequested();
        if (!monitoring.Enabled) return;
        notices?.Count(Notice.DefenceIncident, current.Signals.Count(s => s.NeedsReview && DefenceSignal.IncidentKinds.Contains(s.Kind)));
        notices?.Count(Notice.ThreatBlocked, networkEvents);
        if (current.Signals.Any(s => s.Severity is "High" or "Critical" || s.Kind=="containment-declined"))
            await NotifyAsync(scope.ServiceProvider,db,current,ct);
        // A catch-up or clipped journal must never initiate new containment.
        if (monitoring.Enabled && health == "Monitoring" && File.Exists("/etc/linuxmadesane/active-defence.json"))
        {
            var response = scope.ServiceProvider.GetRequiredService<ActiveDefenceResponse>();
            var state = await response.StatusAsync(ct);
            if (state.Mode is "Protect" or "Lockdown")
            {
                var record = await db.InfrastructureStates.FindAsync([Key(end-60)], ct);
                var observation = record == null ? null : JsonSerializer.Deserialize<DefenceMinute>(record.Json);
                var trigger = state.Policy.AutoLockdownThreshold;
                if (state.Mode == "Lockdown" && trigger is >= 10 and <= 500 &&
                    observation?.Signals.Any(s => s.Kind=="distributed-ssh" && s.Count>=trigger)==true)
                {
                    var previous = await db.InfrastructureStates.FindAsync([Key(end-120)], ct);
                    if (previous != null && JsonSerializer.Deserialize<DefenceMinute>(previous.Json) is {Limited:false} prior &&
                        prior.Signals.Any(s => s.Kind=="distributed-ssh" && s.Count>=trigger))
                    {
                        try { await response.ChangeAsync("lockdown","",null,ct); }
                        catch (InvalidOperationException ex) { log.LogWarning("Active Defence lockdown trial declined: {Reason}",ex.Message); }
                    }
                }
                foreach (var signal in observation?.Signals.Where(s => s.Kind == "ssh-failures").Take(2) ?? [])
                {
                    try { await response.ChangeAsync("block",signal.Source,null,ct); }
                    catch (InvalidOperationException ex) { log.LogWarning("Active Defence declined containment for {Source}: {Reason}",signal.Source,ex.Message); }
                }
            }
        }

    }
    private async Task NotifyAsync(IServiceProvider services,LinuxMadeSaneDbContext db,DefenceMinute minute,CancellationToken ct)
    {
        var recipient = config["ActiveDefence:AlertEmail"]?.Trim().ToUpperInvariant();
        if (string.IsNullOrEmpty(recipient)) return;
        var account = await db.SecurityUsers.AsNoTracking().SingleOrDefaultAsync(u => u.NormalizedEmail==recipient && u.IsEnabled && u.LastLoginAtUtc!=null,ct);
        if (account==null) return;
        var urgency=minute.Signals.Any(s=>s.Severity=="Critical") ? "critical" : minute.Signals.Any(s=>s.Kind=="network-outbound-high") ? "outbound" : minute.Signals.Any(s=>s.Kind=="ssh-approval-required") ? "SSH approval" : "security";
        var key = "defence:last-alert:"+urgency;
        var now = clock.GetUtcNow();
        var state = await db.InfrastructureStates.FindAsync([key],ct);
        if (state != null && now-state.UpdatedAtUtc < TimeSpan.FromHours(1)) return;
        if (state == null) { state=new(){ Key=key,Json="{}" }; db.InfrastructureStates.Add(state); }
        state.UpdatedAtUtc=now;
        await db.SaveChangesAsync(ct);
        try
        {
            var mail=services.GetRequiredService<IEmailDeliveryService>();
            var ssh = string.Join(", ",minute.Signals.Where(s=>s.Kind=="ssh-approval-required").Take(8).Select(s=>System.Net.WebUtility.HtmlEncode(s.Source)));
            var details = ssh.Length==0 ? "" : $"<p>New SSH connections were blocked from {ssh}. If you recognise the source, sign in to the Portal and use Approve SSH source on this machine.</p>";
            var result=await mail.SendHtmlAsync(account.Email,"LMS Active Defence: "+urgency+" activity requires attention",
                $"<p>Security activity was observed at {DateTimeOffset.FromUnixTimeSeconds(minute.Start):u} on {System.Net.WebUtility.HtmlEncode(Environment.MachineName)}. Open Security and Networking → Active Defence for evidence and recovery options.</p>{details}",ct);
            if (!result.Succeeded) log.LogWarning("Active Defence email notification was not delivered");
        }
        catch (Exception ex) when (!ct.IsCancellationRequested) { log.LogWarning("Active Defence email unavailable ({Error})",ex.GetType().Name); }
    }

}
