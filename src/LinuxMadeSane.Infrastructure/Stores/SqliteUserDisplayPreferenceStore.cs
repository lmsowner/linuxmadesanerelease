// Copyright (c) 2026 LMS Developer. All rights reserved.
// Applicable licence and release scope: see LICENSE.md for details.

using LinuxMadeSane.Core.Abstractions;
using LinuxMadeSane.Core.Models;
using LinuxMadeSane.Infrastructure.Persistence;
using LinuxMadeSane.Infrastructure.Persistence.Entities;
using Microsoft.EntityFrameworkCore;

namespace LinuxMadeSane.Infrastructure.Stores;

public sealed class SqliteUserDisplayPreferenceStore(LinuxMadeSaneDbContext dbContext) : IUserDisplayPreferenceStore
{
    public async Task<UserDisplayPreference?> GetAsync(Guid userId, CancellationToken cancellationToken = default)
    {
        var entity = await dbContext.UserDisplayPreferences
            .AsNoTracking()
            .SingleOrDefaultAsync(item => item.UserId == userId, cancellationToken);

        return entity is null ? null : Map(entity);
    }

    public async Task SaveAsync(UserDisplayPreference preference, CancellationToken cancellationToken = default)
    {
        var entity = await dbContext.UserDisplayPreferences
            .SingleOrDefaultAsync(item => item.UserId == preference.UserId, cancellationToken);

        if (entity is null)
        {
            entity = Map(preference);
            dbContext.UserDisplayPreferences.Add(entity);
        }
        else
        {
            entity.ThemePaletteId = preference.ThemePaletteId;
            entity.ThemeMode = preference.ThemeMode;
            entity.FontScalePercent = preference.FontScalePercent;
            entity.AutoCalculateFolderSizes = preference.AutoCalculateFolderSizes;
            entity.TerminalCopyOnSelect = preference.TerminalCopyOnSelect;
            entity.DockerAiActionsApproved = preference.DockerAiActionsApproved;
            entity.NavigationOrderJson = preference.NavigationOrderJson;
            entity.UpdatedAtUtc = preference.UpdatedAtUtc;
        }

        try
        {
            await dbContext.SaveChangesAsync(cancellationToken);
        }
        finally
        {
            // A Blazor circuit may outlive edits made in another window. Compare the
            // next save with the current database row, not this window's last write.
            dbContext.Entry(entity).State = EntityState.Detached;
        }
    }

    private static UserDisplayPreference Map(UserDisplayPreferenceEntity entity) =>
        new(
            entity.UserId,
            entity.ThemePaletteId,
            entity.ThemeMode,
            entity.FontScalePercent,
            entity.TerminalCopyOnSelect,
            entity.DockerAiActionsApproved,
            entity.NavigationOrderJson,
            entity.UpdatedAtUtc,
            entity.AutoCalculateFolderSizes);

    private static UserDisplayPreferenceEntity Map(UserDisplayPreference preference) =>
        new()
        {
            UserId = preference.UserId,
            ThemePaletteId = preference.ThemePaletteId,
            ThemeMode = preference.ThemeMode,
            FontScalePercent = preference.FontScalePercent,
            AutoCalculateFolderSizes = preference.AutoCalculateFolderSizes,
            TerminalCopyOnSelect = preference.TerminalCopyOnSelect,
            DockerAiActionsApproved = preference.DockerAiActionsApproved,
            NavigationOrderJson = preference.NavigationOrderJson,
            UpdatedAtUtc = preference.UpdatedAtUtc
        };
}
