// Copyright (c) 2026 LMS Developer. All rights reserved.
// Applicable licence and release scope: see LICENSE.md for details.

// Copyright (c) 2026 LMS Developer. All rights reserved.
using System.Globalization;

namespace LinuxMadeSane.Infrastructure.Services;

/// <summary>Local monitoring switch. The marker lives beside the LMS database so
/// it survives updates and can also be set when the web console is unavailable.</summary>
public sealed class ActiveDefenceMonitoring(string dataDirectory) : IDisposable
{
    private readonly string off = Path.Combine(dataDirectory, "active-defence.off");
    private readonly Lock gate = new();
    private CancellationTokenSource stop = new();

    public bool Enabled => !File.Exists(off);

    // On Linux the "full" sample measures time when all non-idle tasks
    // were stalled on I/O. Yield to the host well before sustained saturation.
    public bool DiskOverloaded
    {
        get
        {
            if (!OperatingSystem.IsLinux()) return false;
            try { return HighPressure(File.ReadAllText("/proc/pressure/io")); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
        }
    }

    internal static bool HighPressure(string sample)
    {
        const string prefix = "full avg10=";
        foreach (var line in sample.AsSpan().EnumerateLines())
        {
            if (!line.StartsWith(prefix, StringComparison.Ordinal)) continue;
            var field = line[prefix.Length..];
            var end = field.IndexOf(' ');
            return double.TryParse(end < 0 ? field : field[..end], NumberStyles.AllowDecimalPoint,
                CultureInfo.InvariantCulture, out var percent) && percent is >= 25 and <= 100;
        }
        return false;
    }

    public void SetEnabled(bool enabled)
    {
        CancellationTokenSource? previous = null;
        lock (gate)
        {
            if (enabled)
                File.Delete(off);
            else
            {
                if (!File.Exists(off))
                {
                    using var marker = new FileStream(off, FileMode.CreateNew, FileAccess.Write);
                }
                previous = stop;
                stop = new();
            }
        }
        // Never run callbacks under the lock, or reuse a token across an off/on cycle.
        if (previous != null)
        {
            previous.Cancel();
            previous.Dispose();
        }
    }

    public async Task RunIfEnabledAsync(Func<CancellationToken, Task> work, CancellationToken ct)
    {
        CancellationTokenSource linked;
        lock (gate)
        {
            if (!Enabled || DiskOverloaded) return;
            linked = CancellationTokenSource.CreateLinkedTokenSource(ct, stop.Token);
        }
        using (linked)
        {
            try
            {
                linked.Token.ThrowIfCancellationRequested();
                await work(linked.Token);
            }
            catch (OperationCanceledException) when (linked.IsCancellationRequested && !ct.IsCancellationRequested) { }
        }
    }

    public void Dispose() => stop.Dispose();
}
