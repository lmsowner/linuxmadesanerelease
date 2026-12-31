// Copyright (c) 2026 LMS Developer. All rights reserved.
// Applicable licence and release scope: see LICENSE.md for details.
using Microsoft.AspNetCore.Components.Server.Circuits;

namespace LinuxMadeSane.Web.Services;

// The sidebar and Overview header share the existing polling presets and timer.
// This preference belongs to the current browser circuit, not every connected user.
public sealed class OverviewRefreshPreference : CircuitHandler
{
    public static readonly int[] IntervalsSeconds = [0, 1, 2, 5, 10, 30];
    public int PresetIndex { get; private set; } = 2;
    public event Func<Task>? Changed;
    public bool Connected { get; private set; } = true;
    public override Task OnConnectionDownAsync(Circuit circuit, CancellationToken cancellationToken) =>
        SetConnectionAsync(false);
    public override Task OnConnectionUpAsync(Circuit circuit, CancellationToken cancellationToken) =>
        SetConnectionAsync(true);

    private async Task SetConnectionAsync(bool connected)
    {
        if (Connected == connected) return;
        Connected = connected;
        await NotifyAsync();
    }

    public async Task SetAsync(int index)
    {
        index = Math.Clamp(index, 0, IntervalsSeconds.Length - 1);
        if (index == PresetIndex) return;
        PresetIndex = index;
        await NotifyAsync();
    }

    private async Task NotifyAsync()
    {
        if (Changed is { } changed)
            foreach (Func<Task> handler in changed.GetInvocationList()) await handler();
    }
}
