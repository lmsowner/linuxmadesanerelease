// Copyright (c) 2026 LMS Developer. All rights reserved.
// Applicable licence and release scope: see LICENSE.md for details.

using System.Text.Json;
using LinuxMadeSane.Core.Abstractions;
using LinuxMadeSane.Core.Enums;
using LinuxMadeSane.Infrastructure.Persistence;
using LinuxMadeSane.Infrastructure.Persistence.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace LinuxMadeSane.Infrastructure.Services.Notifications;

public sealed record ActivityRow(Activity Kind, int Count, DateTimeOffset LastUtc, string Examples)
{
    public string Name => NotificationSettings.Label(Kind);
}
public sealed record NotificationOverview(NotificationSettings Settings, Guid Revision, bool Verified,
    DateTimeOffset? NextDigestUtc, DateTimeOffset? LastMailUtc, string Status, string Warning,
    int Pending, int AlertAttempts, int Critical, int High, DateTimeOffset? ScanTimeUtc, IReadOnlyList<ActivityRow> Rows);

public sealed class NotificationService(IServiceScopeFactory scopes, ISavedCredentialAccessContext access, TimeProvider clock)
{
    private async Task AuthorizeAsync(CancellationToken ct)
    {
        if (await access.GetAuthenticatedUserIdAsync(ct) is null)
            throw new UnauthorizedAccessException("Administrator access is required for notification settings.");
    }

    public async Task<NotificationOverview> ReadAsync(int days, CancellationToken ct = default)
    {
        await AuthorizeAsync(ct);
        await using var scope = scopes.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<NotificationStore>();
        var (state, _) = await store.ReadAsync(ct);
        var now = clock.GetUtcNow();
        state.Trim(now);
        var start = DateOnly.FromDateTime(now.LocalDateTime).AddDays(1 - Math.Clamp(days, 1, 31));
        var rows = state.Days.Where(d => d.Key >= start).SelectMany(d => d.Value)
            .GroupBy(p => p.Key).OrderBy(g => g.Key)
            .Select(g => new ActivityRow(g.Key, (int)Math.Min(int.MaxValue, g.Sum(p => (long)p.Value.Count)),
                g.Max(p => p.Value.LastUtc), string.Join(", ", g.OrderByDescending(p => p.Value.LastUtc)
                    .SelectMany(p => p.Value.Examples).Distinct().Take(5)))).ToArray();
        return new(state.Settings, state.Revision, await store.VerifiedAsync(ct),
            state.Settings.Enabled ? state.NextDigestUtc : null, state.LastMailUtc, state.Status, state.Warning,
            (int)Math.Min(int.MaxValue, state.Digest.Values.Sum(t => (long)t.Count)), state.Attempts.Count,
            state.Findings.Values.Count(k => k == Activity.Critical), state.Findings.Values.Count(k => k == Activity.High),
            state.ScanTimeUtc, rows);
    }

    public async Task SaveAsync(NotificationSettings settings, Guid revision, CancellationToken ct = default)
    {
        await AuthorizeAsync(ct);
        settings.Validate();
        await using var scope = scopes.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<NotificationStore>();
        var (state, json) = await store.ReadAsync(ct);
        if (settings.Enabled && !await store.VerifiedAsync(ct))
            throw new ArgumentException("Enable Messaging and send a successful test from Email delivery first.");
        var previousRevision = state.Revision;
        var events = scope.ServiceProvider.GetService<NotificationEvents>();
        var now = clock.GetUtcNow();
        if (settings.Enabled && state.Settings.Enabled && state.Settings.Recipient == settings.Recipient && events != null)
        {
            // Fold in the last partial minute before changing rules. The same optimistic
            // write as the worker prevents counting a concurrently committed batch twice.
            foreach (var (kind, count) in events.Snapshot(previousRevision))
                state.Record(kind, "", now, count: count);
        }
        state.Configure(settings, now, clock.LocalTimeZone);
        if (revision != previousRevision || !await store.WriteAsync(state, json, ct))
            throw new ArgumentException("Notification settings changed. Refresh and try again.");
        events?.Configure(state, settings.Enabled);
    }
}

internal sealed class NotificationStore(LinuxMadeSaneDbContext db, IMessagingEmailSettingsStore messaging, TimeProvider clock)
{
    private const string Key = "notification-email";
    internal async Task<bool> VerifiedAsync(CancellationToken ct)
    {
        var settings = await messaging.GetAsync(ct);
        return settings.IsEnabled && settings.Provider != MessagingEmailProvider.Disabled &&
            settings.LastVerifiedAtUtc.HasValue && !string.IsNullOrWhiteSpace(settings.SenderAddress);
    }

    internal async Task<(NotificationState State, string? Json)> ReadAsync(CancellationToken ct)
    {
        var json = await db.InfrastructureStates.AsNoTracking().Where(x => x.Key == Key)
            .Select(x => x.Json).SingleOrDefaultAsync(ct);
        var state = json is null ? new NotificationState() : JsonSerializer.Deserialize<NotificationState>(json)!;
        if (json is not null) state.Settings.UpgradeSavedRules();
        return (state, json);
    }

    internal async Task<bool> WriteAsync(NotificationState state, string? previous, CancellationToken ct)
    {
        var json = JsonSerializer.Serialize(state);
        if (json == previous) return true;
        var now = clock.GetUtcNow();
        if (previous is null)
        {
            db.InfrastructureStates.Add(new InfrastructureStateEntity { Key = Key, Json = json, UpdatedAtUtc = now });
            await db.SaveChangesAsync(ct);
            return true;
        }
        return await db.InfrastructureStates.Where(x => x.Key == Key && x.Json == previous)
            .ExecuteUpdateAsync(u => u.SetProperty(x => x.Json, json).SetProperty(x => x.UpdatedAtUtc, now), ct) == 1;
    }
}
