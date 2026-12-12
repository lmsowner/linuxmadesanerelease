// Copyright (c) 2026 LMS Developer. All rights reserved.
// Applicable licence and release scope: see LICENSE.md for details.

// Copyright (c) 2026 LMS Developer. All rights reserved.
using LinuxMadeSane.Application.Contracts.Scheduling;
using LinuxMadeSane.Application.Interfaces;
using LinuxMadeSane.Core.Abstractions;
using LinuxMadeSane.Core.Enums;
using LinuxMadeSane.Core.Models.Scheduling;
using LinuxMadeSane.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace LinuxMadeSane.Infrastructure.Services;

public sealed class AddressListSchedules(IServiceProvider services, LinuxMadeSaneDbContext db) : IScheduledTaskHandler
{
    public sealed record Entry(Guid Id, ScheduledTaskScheduleMode Mode, bool Enabled, string Summary);

    public async Task<Dictionary<Guid, Entry>> EntriesAsync(CancellationToken ct) =>
        await db.ScheduledTasks.AsNoTracking().Where(t => t.TaskKind == (int)ScheduledTaskKind.AddressListRefresh)
            .Select(t => new Entry(t.Id, (ScheduledTaskScheduleMode)t.ScheduleMode, t.IsEnabled, t.ScheduleSummary))
            .ToDictionaryAsync(t => t.Id, ct);

    internal async Task SaveWithListAsync(Guid id, string alias, ScheduledTaskScheduleMode? mode, NetworkAddressLists store, NetworkAddressList[] lists, CancellationToken ct)
    {
        var scheduler = services.GetRequiredService<IScheduledTaskService>();
        var editor = await scheduler.GetEditorAsync(id, ct);
        if (editor.Id.HasValue && (editor.TaskKind != ScheduledTaskKind.AddressListRefresh || editor.CommandText != alias))
            throw new InvalidOperationException("The refresh task belongs to another resource.");
        var data = services.GetRequiredService<ILinuxSchedulingModuleDataService>();
        var prior = await data.GetTaskAsync(id, ct);
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        try
        {
            if (mode == null)
            {
                await scheduler.DeleteTaskAsync(id, ct);
            }
            else
            {
                if (!editor.Id.HasValue)
                    editor = new ScheduledTaskEditor {
                        Id = id, Name = $"Refresh address list · {alias}", CommandText = alias,
                        TaskKind = ScheduledTaskKind.AddressListRefresh,
                        Minute = System.Security.Cryptography.RandomNumberGenerator.GetInt32(60)
                    };
                editor.IsEnabled = true;
                editor.ScheduleMode = mode.Value;
                await scheduler.SaveTaskAsync(editor, ct);
            }
            await store.WriteAsync(lists, ct);
            await transaction.CommitAsync(ct);
        }
        catch
        {
            await transaction.RollbackAsync(CancellationToken.None);
            if (data is SqliteLinuxSchedulingModuleDataService cron)
                await cron.RestoreAddressListCronAsync(id, prior, CancellationToken.None);
            throw;
        }
    }

    public bool CanHandle(ScheduledTaskDefinition task) => task.TaskKind == ScheduledTaskKind.AddressListRefresh;

    public async Task<ScheduledTaskRunResult> ExecuteAsync(ScheduledTaskDefinition task, CancellationToken ct)
    {
        var lists = services.GetRequiredService<NetworkAddressLists>();
        var list = (await lists.ReadAsync(ct)).SingleOrDefault(l => l.ScheduleId == task.Id && l.Name == task.CommandText);
        if (list?.Url == null)
            return new(false, "The internet address list for this task is no longer available.");
        try
        {
            var imported = await NetworkAddressLists.DownloadAsync(list.Url, ct);
            await services.GetRequiredService<NetworkThreatProtection>().SaveListAsync(list with {
                Imported = imported, ImportedAt = DateTimeOffset.UtcNow
            }, list.Revision, false, null, ct);
            return new(true, $"Refreshed {list.Name} with {imported.Length:N0} imported networks.");
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            var reason = ex is InvalidOperationException ? ex.Message :
                ex is HttpRequestException { StatusCode: { } status } ? $"Provider returned HTTP {(int)status}." :
                "Check the provider and the network connection.";
            return new(false, $"Refresh failed for {list.Name}. {reason} The last successful import is retained.");
        }
    }
}
