// Copyright (c) 2026 LMS Developer. All rights reserved.
// Applicable licence and release scope: see LICENSE.md for details.

using LinuxMadeSane.Infrastructure.Services.Infrastructure;

namespace LinuxMadeSane.Tests;

public sealed class TimeStatusTests
{
    [Fact]
    public void SyncMarkerShowsUtcTimestampAndAdvancesIndependentOfStatusRefresh()
    {
        var path = Path.GetTempFileName();
        try
        {
            var time = new DateTime(2026, 12, 29, 15, 32, 32, DateTimeKind.Utc);
            File.SetLastWriteTimeUtc(path, time);
            Assert.Equal("2026-12-29 15:32:32 UTC", InfrastructureDiagnosticsService.LastTimesyncdUpdate(path));
            File.SetLastWriteTimeUtc(path, time.AddMinutes(34));
            Assert.Equal("2026-12-29 16:06:32 UTC", InfrastructureDiagnosticsService.LastTimesyncdUpdate(path));
        }
        finally { File.Delete(path); }
        Assert.Contains("No synchronization timestamp", InfrastructureDiagnosticsService.LastTimesyncdUpdate(path));
    }

    [Fact]
    public void TimesyncdReportsUpstreamAndSignedOffset()
    {
        var summary = InfrastructureDiagnosticsService.ParseTimeSource("systemd-timesyncd.service",
            "       Server: 192.0.2.1 (ntp.example.org)\n  Offset: -533us\n");
        Assert.Equal("192.0.2.1 (ntp.example.org)", summary.Source);
        Assert.Equal("-533us", summary.Offset);
    }
}
