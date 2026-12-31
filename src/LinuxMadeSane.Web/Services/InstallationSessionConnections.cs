// Copyright (c) 2026 LMS Developer. All rights reserved.
// Applicable licence and release scope: see LICENSE.md for details.

using System.Collections.Concurrent;

namespace LinuxMadeSane.Web.Services;

// WebSocket requests outlive cookie validation. Close them when their bootstrap grant ends.
public sealed class InstallationSessionConnections(InstallationAdministrator administrator, ILogger<InstallationSessionConnections> logger) : BackgroundService
{
    private readonly ConcurrentDictionary<HttpContext, (string Session, bool Recovery)> connections = new();
    public void Track(HttpContext context, string session) => connections.TryAdd(context, (session, false));
    internal void TrackRecovery(HttpContext context, string session) => connections.TryAdd(context, (session, true));
    public void Remove(HttpContext context) => connections.TryRemove(context, out _);

    public async Task RevokeInvalidAsync(CancellationToken ct)
    {
        if (connections.IsEmpty) return;
        foreach (var group in connections.ToArray().GroupBy(x => x.Value))
        {
            bool valid;
            try
            {
                valid = group.Key.Recovery
                    ? await administrator.ValidConsoleRecoveryAsync(group.Key.Session, ct)
                    : await administrator.ValidSessionAsync(group.Key.Session, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "Could not verify the installation or recovery session. Closing its connections.");
                valid = false;
            }
            if (!valid)
                foreach (var entry in group)
                    if (connections.TryRemove(entry.Key, out _)) entry.Key.Abort();
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(2));
        while (await timer.WaitForNextTickAsync(stoppingToken))
            await RevokeInvalidAsync(stoppingToken);
    }
}
