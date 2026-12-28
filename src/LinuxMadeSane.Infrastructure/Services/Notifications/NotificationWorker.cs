// Copyright (c) 2026 LMS Developer. All rights reserved.
// Applicable licence and release scope: see LICENSE.md for details.

using LinuxMadeSane.Core.Models;
using System.Text.Json;
using LinuxMadeSane.Core.Abstractions;
using LinuxMadeSane.Infrastructure.Services.Vulnerabilities;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace LinuxMadeSane.Infrastructure.Services.Notifications;

internal sealed class NotificationWorker(IServiceScopeFactory scopes, TimeProvider clock, ILogger<NotificationWorker> logger)
    : BackgroundService
{
    private static readonly string Instance = Guid.NewGuid().ToString("N");

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(1));
        await Task.Delay(TimeSpan.FromSeconds(5), stoppingToken);
        do
        {
            try { await TickAsync(stoppingToken); }
            catch (Exception e) when (!stoppingToken.IsCancellationRequested)
            {
                logger.LogWarning("Could not check notification activity ({Reason}).", e.GetType().Name);
            }
        } while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    internal async Task TickAsync(CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var provider = scope.ServiceProvider;
        var store = provider.GetRequiredService<NotificationStore>();
        var events = provider.GetService<NotificationEvents>();
        var expected = events?.Revision;
        var (state, previous) = await store.ReadAsync(ct);
        var enabled = state.Settings.Enabled && await store.VerifiedAsync(ct);
        events?.Configure(state, enabled, expected);
        if (!enabled) return;
        var now = clock.GetUtcNow();
        state.Trim(now);
        var warnings = new List<string>();
        var rules = state.Settings.Rules;
        if (state.Watches(Activity.Host, Activity.Storage, Activity.DiskRecovered, Activity.LmsRestart, Activity.RebootPending)
            || ServiceMonitoring(rules))
        {
            string? boot = null;
            double? free = null;
            try
            {
                boot = (await File.ReadAllTextAsync("/proc/sys/kernel/random/boot_id", ct)).Trim();
                var disk = new DriveInfo("/");
                if (disk.TotalSize > 0) free = disk.AvailableFreeSpace * 100d / disk.TotalSize;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                warnings.Add("Some host statistics are unavailable.");
            }
            state.ObserveHost(boot, Instance, File.Exists("/var/run/reboot-required"), free, now);
        }
        if (ServiceMonitoring(rules))
        {
            try
            {
                var result = await provider.GetRequiredService<ILinuxCommandRunner>().RunAsync(
                    new("systemctl", ["list-units", "--type=service", "--all", "--plain", "--no-legend", "--no-pager"],
                        false, TimeSpan.FromSeconds(10), "Check service transitions for notifications"), false, ct);
                if (result.ExitCode != 0) throw new InvalidOperationException();
                var units = ParseServices(result.StandardOutput, state.Services);
                state.ObserveServices(units, now);
            }
            catch (Exception) when (!ct.IsCancellationRequested)
            {
                warnings.Add("Service status unavailable. The previous snapshot is retained.");
            }
        }
        if (state.Watches(Activity.Critical, Activity.High, Activity.ScanCompleted))
        {
            try
            {
                var scans = provider.GetRequiredService<VulnerabilityStore>();
                if (await scans.LatestScanIdAsync(ct) is { } id && state.ScanId != id)
                    state.ObserveReport(await scans.ReadReportAsync(id, ct) ?? throw new InvalidDataException(), now);
            }
            catch (Exception) when (!ct.IsCancellationRequested)
            {
                warnings.Add("The latest vulnerability report could not be read.");
            }
        }
        await state.ObserveAdditionalAsync(provider, now, warnings, ct);
        state.Warning = string.Join(" ", warnings);

        // Commit the counts before attempting delivery. A failed save leaves them
        // available for the next check, without losing events arriving during I/O.
        var batch = events?.Snapshot(state.Revision);
        if (batch is { Count: > 0 })
        {
            foreach (var (kind, count) in batch) state.Record(kind, "", now, count: count);
            if (!await store.WriteAsync(state, previous, ct)) return;
            events!.Acknowledge(state.Revision, batch);
            previous = JsonSerializer.Serialize(state);
        }
        await DeliverAsync(provider, store, state, previous, now, ct);
    }

    private static bool ServiceMonitoring(Dictionary<Activity, MailRule> rules) =>
        rules[Activity.Failure] != MailRule.Off || rules[Activity.Started] != MailRule.Off ||
        rules[Activity.Stopped] != MailRule.Off || rules[Activity.Recovered] != MailRule.Off;

    internal static Dictionary<string, string> ParseServices(string output, Dictionary<string, string>? previous)
    {
        var units = new Dictionary<string, string>();
        var rows = 0;
        foreach (var line in output.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            var row = SqliteLinuxServiceModuleDataService.ParseListUnitRow(line);
            if (row is null || !row.UnitName.EndsWith(".service", StringComparison.Ordinal)) continue;
            rows++;
            if (row.ActiveState == "failed") units[row.UnitName] = "failed";
            else if (row.SubState == "running") units[row.UnitName] = "running";
            else if (row.ActiveState is "activating" or "deactivating" or "reloading" &&
                     previous?.TryGetValue(row.UnitName, out var prior) == true) units[row.UnitName] = prior;
        }
        if (rows == 0) throw new InvalidDataException();
        return units;
    }

    // One durable claim per message. Concurrent edits supersede the poll. A process
    // restart or failed delivery must not turn the next timer tick into a retry loop.
    internal async Task DeliverAsync(IServiceProvider provider, NotificationStore store, NotificationState state,
        string? previous, DateTimeOffset now, CancellationToken ct)
    {
        var settings = state.Settings;
        var due = now >= state.NextDigestUtc;
        var summary = due && state.Digest.Count > 0;
        if (due && !summary) state.NextDigestUtc = settings.Next(now, clock.LocalTimeZone);
        var canAlert = state.Alerts.Count > 0 && state.Attempts.Count < settings.AlertLimit &&
            !state.Attempts.Any(a => a > now.AddHours(-1));
        if (state.RetryUtc > now || !(summary || canAlert))
        {
            await store.WriteAsync(state, previous, ct);
            return;
        }

        var kind = summary ? $"{settings.Frequency} summary" : "Priority alert";
        var totals = summary ? state.Digest : state.Alerts;
        if (!summary) state.Attempts.Add(now);
        state.RetryUtc = now.AddHours(1);
        state.Status = $"{kind} delivery pending";
        if (!await store.WriteAsync(state, previous, ct)) return;
        var claim = JsonSerializer.Serialize(state);
        var (_, current) = await store.ReadAsync(ct);
        if (claim != current || !await store.VerifiedAsync(ct)) return;

        var sent = false;
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(45));
            var mail = NotificationEmail.Compose(provider.GetRequiredService<LoginBrand>(), Environment.MachineName, kind,
                totals.Select(p => new ActivityRow(p.Key, p.Value.Count, p.Value.LastUtc, string.Join(", ", p.Value.Examples))), now);
            var result = await provider.GetRequiredService<IEmailDeliveryService>().SendHtmlAsync(settings.Recipient,
                mail.Subject, mail.Html, timeout.Token);
            sent = result.Succeeded;
        }
        catch (Exception) when (!ct.IsCancellationRequested) { /* Never log provider errors containing credentials. */ }

        if (sent)
        {
            state.LastMailUtc = now;
            state.Status = $"{kind} accepted by Messaging";
            state.RetryUtc = null;
            if (summary)
            {
                state.Digest.Clear();
                state.NextDigestUtc = settings.Next(now, clock.LocalTimeZone);
            }
            state.Alerts.Clear();
        }
        else state.Status = $"{kind} failed. Check Email delivery. Activity retained for a later attempt.";
        await store.WriteAsync(state, claim, ct);
    }
}
