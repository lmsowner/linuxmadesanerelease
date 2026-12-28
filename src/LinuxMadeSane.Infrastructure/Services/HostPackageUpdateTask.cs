// Copyright (c) 2026 LMS Developer. All rights reserved.
// Applicable licence and release scope: see LICENSE.md for details.

using System.Globalization;
using LinuxMadeSane.Application.Contracts.Updates;
using LinuxMadeSane.Application.Interfaces;
using LinuxMadeSane.Core.Abstractions;
using LinuxMadeSane.Core.Enums;
using LinuxMadeSane.Core.Models.Scheduling;
using LinuxMadeSane.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace LinuxMadeSane.Infrastructure.Services;

public sealed class HostPackageUpdateTask(
    IHostSystemUpdateService updates,
    LinuxMadeSaneDbContext db,
    TimeProvider clock) : IScheduledTaskHandler
{
    public bool CanHandle(ScheduledTaskDefinition task) => task.TaskKind == ScheduledTaskKind.HostPackageUpdates;

    public async Task<ScheduledTaskRunResult> ExecuteAsync(ScheduledTaskDefinition task, CancellationToken token)
    {
        if (!CanHandle(task) || task.Id != HostUpdateScheduleSettings.TaskId || !task.IsEnabled || task.RunAsUser != "root")
            return new(false, "This package update task is inactive.");

        var settings = await updates.GetScheduleAsync(token);
        if (!settings.ManagedByScheduler || !settings.Enabled || !settings.ApplyPackageUpdates)
            return new(false, "Scheduled package updates are off.");
        return await ApplyAsync(settings, token);
    }

    internal async Task RunLegacyAsync(HostUpdateScheduleSettings expected, CancellationToken token)
    {
        // A save between the timer tick and dispatch may have handed execution to cron.
        if (expected == await updates.GetScheduleAsync(token))
            await ApplyAsync(expected, token);
    }

    private async Task<ScheduledTaskRunResult> ApplyAsync(HostUpdateScheduleSettings settings, CancellationToken token)
    {
        var mode = settings.UseDistUpgrade ? HostPackageUpdateMode.DistUpgrade
            : settings.SecurityOnly ? HostPackageUpdateMode.SecurityOnly : HostPackageUpdateMode.AllPackages;
        var started = clock.GetLocalNow();
        var result = await updates.ApplyPackageUpdatesAsync(mode, settings.RebootIfRequired, token);
        var success = result.Job.State == HostSystemUpdateJobState.Completed;
        var summary = success ? $"{result.Job.Summary} ({result.UpgradeableCount} remaining)"
            : result.Job.State == HostSystemUpdateJobState.Failed ? result.Job.Summary
            : "Skipped because another maintenance operation was running.";

        // A long-running update must never overwrite edits made while it was running.
        var finished = clock.GetUtcNow();
        var day = started.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        await db.HostUpdateSchedules.Where(row => row.Id == 1).ExecuteUpdateAsync(set => set
            .SetProperty(row => row.LastRunAtUtc, finished)
            .SetProperty(row => row.LastRunSummary, summary)
            .SetProperty(row => row.LastRunDayKey, day), token);
        return new(success, summary);
    }
}
