// Copyright (c) 2026 LMS Developer. All rights reserved.
// Applicable licence and release scope: see LICENSE.md for details.

using LinuxMadeSane.Application.Contracts.Updates;
using LinuxMadeSane.Application.Interfaces;
using LinuxMadeSane.Application.Services;
using LinuxMadeSane.Core.Abstractions;
using LinuxMadeSane.Core.Enums;
using LinuxMadeSane.Infrastructure.Services;
using LinuxMadeSane.Infrastructure.Persistence;
using LinuxMadeSane.Infrastructure.Persistence.Entities;
using Microsoft.EntityFrameworkCore;

namespace LinuxMadeSane.Infrastructure.Stores;

public sealed class SqliteHostUpdateScheduleStore(
    LinuxMadeSaneDbContext dbContext,
    IScheduledTaskService scheduler,
    ILinuxSchedulingModuleDataService data) : IHostUpdateScheduleStore
{
    private const int SingletonId = 1;

    public async Task<HostUpdateScheduleSettings> GetAsync(CancellationToken cancellationToken = default)
    {
        var entity = await dbContext.HostUpdateSchedules
            .AsNoTracking()
            .SingleOrDefaultAsync(item => item.Id == SingletonId, cancellationToken);
        if (entity is null) return DefaultSettings();

        // Existing daily schedules keep running until explicitly saved in Scheduler.
        var settings = Map(entity);
        var task = await data.GetTaskAsync(HostUpdateScheduleSettings.TaskId, cancellationToken);
        if (task is null) return settings;
        if (task.TaskKind != ScheduledTaskKind.HostPackageUpdates)
            throw new InvalidOperationException("The package update task ID is already in use.");
        return settings with
        {
            ManagedByScheduler = true,
            Enabled = task.IsEnabled,
            ScheduleMode = task.ScheduleMode,
            HourLocal = task.Hour,
            MinuteLocal = task.Minute,
            DayOfMonth = task.DayOfMonth,
            DaysOfWeekCsv = task.DaysOfWeekCsv,
            CustomCronExpression = task.CustomCronExpression
        };
    }

    public async Task<HostUpdateScheduleSettings> SaveAsync(
        HostUpdateScheduleSettings settings,
        CancellationToken cancellationToken = default)
    {
        if (settings.SecurityOnly && settings.UseDistUpgrade)
            throw new InvalidOperationException("Choose security updates or dist-upgrade.");
        var editor = settings.ToTaskEditor();
        ScheduledTaskCompiler.ValidateAndThrow(editor);

        await using var transaction = await dbContext.Database.BeginTransactionAsync(cancellationToken);
        var prior = await data.GetTaskAsync(HostUpdateScheduleSettings.TaskId, cancellationToken);
        if (prior is not null && prior.TaskKind != ScheduledTaskKind.HostPackageUpdates)
            throw new InvalidOperationException("The package update task ID is already in use.");
        try
        {
            var entity = await dbContext.HostUpdateSchedules
                .SingleOrDefaultAsync(item => item.Id == SingletonId, cancellationToken);
            if (entity is null)
            {
                entity = new HostUpdateScheduleEntity { Id = SingletonId };
                dbContext.HostUpdateSchedules.Add(entity);
            }

            // Only cron can trigger this schedule after the handover, even if the task is deleted.
            entity.Enabled = false;
            entity.HourLocal = settings.HourLocal;
            entity.MinuteLocal = settings.MinuteLocal;
            entity.ApplyPackageUpdates = settings.ApplyPackageUpdates;
            entity.SecurityOnly = settings.SecurityOnly;
            entity.UseDistUpgrade = settings.UseDistUpgrade;
            entity.RebootIfRequired = settings.RebootIfRequired;
            entity.UpdatedAtUtc = settings.UpdatedAtUtc;
            await scheduler.SaveTaskAsync(editor, cancellationToken);
            await dbContext.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        }
        catch
        {
            await transaction.RollbackAsync(CancellationToken.None);
            if (data is SqliteLinuxSchedulingModuleDataService cron)
                await cron.RestoreCronAsync(HostUpdateScheduleSettings.TaskId, prior, CancellationToken.None);
            throw;
        }
        return await GetAsync(cancellationToken);
    }

    private static HostUpdateScheduleSettings DefaultSettings() =>
        new(
            Enabled: false,
            HourLocal: 3,
            MinuteLocal: 0,
            ApplyPackageUpdates: true,
            SecurityOnly: false,
            UseDistUpgrade: false,
            RebootIfRequired: false,
            LastRunAtUtc: null,
            LastRunSummary: null,
            LastRunDayKey: null,
            UpdatedAtUtc: DateTimeOffset.UtcNow);

    private static HostUpdateScheduleSettings Map(HostUpdateScheduleEntity entity) =>
        new(
            entity.Enabled,
            entity.HourLocal,
            entity.MinuteLocal,
            entity.ApplyPackageUpdates,
            entity.SecurityOnly,
            entity.UseDistUpgrade,
            entity.RebootIfRequired,
            entity.LastRunAtUtc,
            entity.LastRunSummary,
            entity.LastRunDayKey,
            entity.UpdatedAtUtc);
}
