// Copyright (c) 2026 LMS Developer. All rights reserved.
// Applicable licence and release scope: see LICENSE.md for details.

using LinuxMadeSane.Application.Interfaces;
using LinuxMadeSane.Core.Abstractions;
using LinuxMadeSane.Core.Models;
using System.Text.Json;

namespace LinuxMadeSane.Application.Services;

public sealed class UserDisplayPreferenceService(IUserDisplayPreferenceStore store) : IUserDisplayPreferenceService
{
    private const string DefaultPaletteId = "smooth-grey";
    private const string DefaultThemeMode = "auto";
    private const int MinimumFontScalePercent = 90;
    private const int MaximumFontScalePercent = 180;

    public Task<UserDisplayPreference?> GetAsync(Guid userId, CancellationToken cancellationToken = default) =>
        store.GetAsync(userId, cancellationToken);

    public async Task<UserDisplayPreference> SaveAsync(
        Guid userId,
        string themePaletteId,
        string themeMode,
        int fontScalePercent,
        CancellationToken cancellationToken = default)
    {
        var preference = (await ForUpdateAsync(userId, cancellationToken)) with
        {
            ThemePaletteId = NormalizePaletteId(themePaletteId),
            ThemeMode = NormalizeThemeMode(themeMode),
            FontScalePercent = Math.Clamp(fontScalePercent, MinimumFontScalePercent, MaximumFontScalePercent)
        };

        await store.SaveAsync(preference, cancellationToken);
        return preference;
    }

    public async Task<UserDisplayPreference> SaveAutoCalculateFolderSizesAsync(
        Guid userId, bool enabled, CancellationToken cancellationToken = default)
    {
        var preference = (await ForUpdateAsync(userId, cancellationToken)) with
        {
            AutoCalculateFolderSizes = enabled
        };

        await store.SaveAsync(preference, cancellationToken);
        return preference;
    }

    public async Task<UserDisplayPreference> SaveTerminalCopyOnSelectAsync(
        Guid userId,
        bool enabled,
        CancellationToken cancellationToken = default)
    {
        var preference = (await ForUpdateAsync(userId, cancellationToken)) with
        {
            TerminalCopyOnSelect = enabled
        };

        await store.SaveAsync(preference, cancellationToken);
        return preference;
    }

    public async Task<UserDisplayPreference> SaveDockerAiActionsApprovedAsync(
        Guid userId,
        bool approved,
        CancellationToken cancellationToken = default)
    {
        var preference = (await ForUpdateAsync(userId, cancellationToken)) with
        {
            DockerAiActionsApproved = approved
        };

        await store.SaveAsync(preference, cancellationToken);
        return preference;
    }

    public async Task<UserDisplayPreference> SaveNavigationOrderAsync(
        Guid userId,
        IReadOnlyList<string> navigationOrder,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(navigationOrder);
        if (navigationOrder.Count > 64 || navigationOrder.Any(path =>
                string.IsNullOrWhiteSpace(path) || path.Length > 128 || !path.StartsWith('/')) ||
            navigationOrder.Distinct(StringComparer.Ordinal).Count() != navigationOrder.Count)
        {
            throw new ArgumentException("Navigation order contains invalid or duplicate paths.", nameof(navigationOrder));
        }

        var preference = (await ForUpdateAsync(userId, cancellationToken)) with
        {
            NavigationOrderJson = JsonSerializer.Serialize(navigationOrder)
        };

        await store.SaveAsync(preference, cancellationToken);
        return preference;
    }

    // Each control changes its own field without resetting the rest of the profile.
    private async Task<UserDisplayPreference> ForUpdateAsync(Guid userId, CancellationToken cancellationToken)
    {
        var existing = await store.GetAsync(userId, cancellationToken);
        var now = DateTimeOffset.UtcNow;
        return existing is null
            ? new UserDisplayPreference(userId, DefaultPaletteId, DefaultThemeMode, 100, false, false, "[]", now)
            : existing with { UpdatedAtUtc = now };
    }

    private static string NormalizePaletteId(string paletteId) =>
        string.IsNullOrWhiteSpace(paletteId)
            ? DefaultPaletteId
            : paletteId.Trim();

    private static string NormalizeThemeMode(string themeMode)
    {
        var normalized = (themeMode ?? string.Empty).Trim().ToLowerInvariant();
        return normalized is "light" or "dark" or "auto"
            ? normalized
            : DefaultThemeMode;
    }
}
