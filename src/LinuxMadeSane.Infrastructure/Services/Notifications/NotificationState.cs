// Copyright (c) 2026 LMS Developer. All rights reserved.
// Applicable licence and release scope: see LICENSE.md for details.

using System.Net.Mail;
using LinuxMadeSane.Core.Models.Vulnerabilities;

namespace LinuxMadeSane.Infrastructure.Services.Notifications;

public enum ReportFrequency { Daily, Weekly, Monthly }
public enum MailRule { Off, Summary, Alert }

public sealed class NotificationSettings
{
    public bool Enabled { get; set; }
    public string Recipient { get; set; } = "";
    public ReportFrequency Frequency { get; set; }
    public int Hour { get; set; } = 8;
    public int AlertLimit { get; set; } = 2;
    public Dictionary<Activity, MailRule> Rules { get; set; } =
        NotificationCatalog.Rules.ToDictionary(p => p.Key, p => p.Value.Recommended);

    public static string Label(Activity kind) => NotificationCatalog.Rules[kind].Name;

    internal void UpgradeSavedRules()
    {
        // A saved plan must never start mailing new categories just because LMS updated.
        // Split rules keep the delivery mode of their original category.
        foreach (var kind in NotificationCatalog.Rules.Keys)
        {
            Rules.TryAdd(kind, kind switch
            {
                Activity.LmsRestart or Activity.RebootPending => Rules.GetValueOrDefault(Activity.Host),
                Activity.DiskRecovered => Rules.GetValueOrDefault(Activity.Storage),
                _ => MailRule.Off
            });
        }
    }

    internal void Validate()
    {
        Recipient = Recipient.Trim();
        if ((Enabled || Recipient.Length > 0) && (Recipient.Length > 254 || Recipient.Any(char.IsControl) ||
            !MailAddress.TryCreate(Recipient, out var address) || address.Address != Recipient))
            throw new ArgumentException("Enter one email address or distribution list.");
        if (!Enum.IsDefined(Frequency) || Hour is < 0 or > 23 || AlertLimit is < 1 or > 6 ||
            Rules.Count != Enum.GetValues<Activity>().Length ||
            Enum.GetValues<Activity>().Any(k => !Rules.TryGetValue(k, out var rule) || !Enum.IsDefined(rule)))
            throw new ArgumentException("Check the schedule, alert limit and delivery rules.");
        if (Enabled && Rules.Values.All(v => v == MailRule.Off))
            throw new ArgumentException("Choose at least one activity to include.");
    }

    internal DateTimeOffset Next(DateTimeOffset now, TimeZoneInfo zone)
    {
        var day = TimeZoneInfo.ConvertTime(now, zone).Date;
        while (true)
        {
            if (Frequency == ReportFrequency.Daily ||
                Frequency == ReportFrequency.Weekly && day.DayOfWeek == DayOfWeek.Monday ||
                Frequency == ReportFrequency.Monthly && day.Day == 1)
            {
                var local = day.AddHours(Hour);
                while (zone.IsInvalidTime(local)) local = local.AddMinutes(1);
                var utc = TimeZoneInfo.ConvertTimeToUtc(local, zone);
                if (utc > now) return utc;
            }
            day = day.AddDays(1);
        }
    }
}

// Store totals and bounded examples only. Never put raw journal lines, command output
// or vulnerability descriptions in the database or in an email.
internal sealed class ActivityTotals
{
    public int Count { get; set; }
    public DateTimeOffset LastUtc { get; set; }
    public List<string> Examples { get; set; } = [];

    internal void Add(string detail, DateTimeOffset now, int count = 1)
    {
        Count = (int)Math.Min(int.MaxValue, (long)Count + count);
        if (now > LastUtc) LastUtc = now;
        if (detail.Length > 140) detail = detail[..139] + "…";
        if (detail.Length > 0 && !Examples.Contains(detail) && Examples.Count < 5) Examples.Add(detail);
    }
}

internal sealed partial class NotificationState
{
    public NotificationSettings Settings { get; set; } = new();
    public Guid Revision { get; set; }
    public DateTimeOffset SinceUtc { get; set; }
    public DateTimeOffset NextDigestUtc { get; set; }
    public DateTimeOffset? LastMailUtc { get; set; }
    public DateTimeOffset? RetryUtc { get; set; }
    public string Status { get; set; } = "";
    public string Warning { get; set; } = "";
    public List<DateTimeOffset> Attempts { get; set; } = [];
    public Dictionary<DateOnly, Dictionary<Activity, ActivityTotals>> Days { get; set; } = [];
    public Dictionary<Activity, ActivityTotals> Digest { get; set; } = [];
    public Dictionary<Activity, ActivityTotals> Alerts { get; set; } = [];
    public Dictionary<string, DateTimeOffset> MutedUntil { get; set; } = [];
    public Dictionary<string, string>? Services { get; set; }
    public string? Boot { get; set; }
    public string? Instance { get; set; }
    public bool? RebootPending { get; set; }
    public bool? LowDisk { get; set; }
    public Guid? ScanId { get; set; }
    public DateTimeOffset? ScanTimeUtc { get; set; }
    public Dictionary<string, Activity> Findings { get; set; } = [];

    internal void Configure(NotificationSettings settings, DateTimeOffset now, TimeZoneInfo zone)
    {
        if (!Settings.Enabled || !settings.Enabled || Settings.Recipient != settings.Recipient)
        {
            // Never deliver a previous recipient's backlog to a different address.
            SinceUtc = now;
            Days.Clear();
            Digest.Clear();
            Alerts.Clear();
            MutedUntil.Clear();
            LastMailUtc = RetryUtc = null;
            Status = Warning = "";
            Services = null;
            Boot = Instance = null;
            LowDisk = RebootPending = null;
            ScanId = null;
            ScanTimeUtc = null;
            Findings.Clear();
            ResetObservations();
        }
        if (DockerRules.Any(k => Settings.Rules[k] == MailRule.Off && settings.Rules[k] != MailRule.Off))
        {
            DockerUntil = now.ToUnixTimeSeconds() + 1;
            UnhealthyContainers.Clear();
        }
        if (!Watches(Activity.PortalLost, Activity.PortalRestored)) PortalOverdue = null;
        if (!Watches(Activity.CpuPressure, Activity.MemoryPressure, Activity.PressureCleared))
        {
            CpuTotal = null;
            BusyChecks = LowMemoryChecks = 0;
        }
        if (!Watches(Activity.Failure, Activity.Started, Activity.Stopped, Activity.Recovered)) Services = null;
        if (settings.Rules[Activity.Critical] == MailRule.Off && settings.Rules[Activity.High] == MailRule.Off &&
            settings.Rules[Activity.ScanCompleted] == MailRule.Off)
        {
            ScanId = null;
            ScanTimeUtc = null;
            Findings.Clear();
        }
        foreach (var (kind, rule) in settings.Rules)
        {
            if (rule == MailRule.Off) Digest.Remove(kind);
            if (rule != MailRule.Alert) Alerts.Remove(kind);
        }
        if (!Settings.Enabled || Settings.Hour != settings.Hour || Settings.Frequency != settings.Frequency)
            NextDigestUtc = settings.Next(now, zone);
        Revision = Guid.NewGuid();
        Settings = settings;
    }

    internal void Record(Activity kind, string detail, DateTimeOffset now, bool baseline = false, int count = 1)
    {
        var rule = Settings.Rules[kind];
        if (rule == MailRule.Off) return;
        var today = DateOnly.FromDateTime(now.LocalDateTime);
        if (!Days.TryGetValue(today, out var day)) Days[today] = day = [];
        Add(day);
        Add(Digest);
        if (baseline || rule != MailRule.Alert || Attempts.Count >= Settings.AlertLimit) return;
        var key = $"{kind}/{detail}";
        if (MutedUntil.GetValueOrDefault(key) > now) return;
        if (MutedUntil.Count < 1024) MutedUntil[key] = now.AddHours(24);
        Add(Alerts);

        void Add(Dictionary<Activity, ActivityTotals> totals)
        {
            if (!totals.TryGetValue(kind, out var row)) totals[kind] = row = new();
            row.Add(detail, now, count);
        }
    }

    internal void ObserveHost(string? boot, string instance, bool pending, double? freePercent, DateTimeOffset now)
    {
        if (Boot is not null && boot is not null && Boot != boot)
        {
            Record(Activity.Host, "Server rebooted", now);
            Services = null; // A reboot is one event, not a stop and start for every unit.
        }
        else if (Instance is not null && Instance != instance)
            Record(Activity.LmsRestart, "LMS restarted", now);
        Boot = boot ?? Boot;
        Instance = instance;
        if (pending && RebootPending != true) Record(Activity.RebootPending, "Linux requested a reboot", now, RebootPending is null);
        RebootPending = pending;
        if (freePercent < 10 && LowDisk != true)
        {
            Record(Activity.Storage, "Less than 10% free on /", now);
            LowDisk = true;
        }
        else if (freePercent >= 15 && LowDisk == true)
        {
            Record(Activity.DiskRecovered, "At least 15% free on /", now);
            LowDisk = false;
        }
    }

    internal void ObserveServices(Dictionary<string, string> units, DateTimeOffset now)
    {
        foreach (var (name, current) in units)
        {
            var previous = Services?.GetValueOrDefault(name);
            if (current == previous) continue;
            if (current == "failed") Record(Activity.Failure, name, now, Services is null);
            else if (Services is not null && current == "running")
                Record(previous == "failed" ? Activity.Recovered : Activity.Started, name, now);
            else if (previous == "running") Record(Activity.Stopped, name, now);
        }
        if (Services is not null)
            foreach (var (name, previous) in Services)
                if (previous == "running" && !units.ContainsKey(name)) Record(Activity.Stopped, name, now);
        Services = units;
    }

    internal void ObserveReport(VulnerabilityReport report, DateTimeOffset now)
    {
        if (ScanId == report.ScanId) return;
        var risks = new Dictionary<string, Activity>();
        foreach (var finding in report.Findings)
        {
            if (finding.Assessment == VulnerabilityAssessment.NotAffected || !string.IsNullOrWhiteSpace(finding.PrerequisiteAbsent)
                || string.IsNullOrWhiteSpace(finding.Id) || finding.Id.Length > 100) continue;
            var id = finding.Id.Trim().ToUpperInvariant();
            if (finding.KnownExploited == true || finding.Severity.Equals("critical", StringComparison.OrdinalIgnoreCase))
                risks[id] = Activity.Critical;
            else if (finding.Severity.Equals("high", StringComparison.OrdinalIgnoreCase))
                risks.TryAdd(id, Activity.High);
        }
        foreach (var (id, risk) in risks)
            if (!Findings.TryGetValue(id, out var previous) || risk < previous)
                Record(risk, id, now, report.CompletedAtUtc <= SinceUtc);
        if (report.CompletedAtUtc > SinceUtc) Record(Activity.ScanCompleted, "Package assessment", now);
        Findings = risks;
        ScanId = report.ScanId;
        ScanTimeUtc = report.CompletedAtUtc;
    }

    internal void Trim(DateTimeOffset now)
    {
        var oldest = DateOnly.FromDateTime(now.LocalDateTime).AddDays(-30);
        foreach (var date in Days.Keys.Where(d => d < oldest).ToArray()) Days.Remove(date);
        foreach (var key in MutedUntil.Where(p => p.Value <= now).Select(p => p.Key).ToArray()) MutedUntil.Remove(key);
        Attempts.RemoveAll(at => at <= now.AddDays(-1));
    }
}
