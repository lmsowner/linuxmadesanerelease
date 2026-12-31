// Copyright (c) 2026 LMS Developer. See LICENSE.md.
using LinuxMadeSane.Web.Services.Virtualisation;

namespace LinuxMadeSane.Tests.Security;

public sealed class VirtualSnapshotTests
{
    [Fact]
    public void RequiresUniqueDiskOnlyLmsPoints()
    {
        var id = Guid.NewGuid();
        string Row(string name, int state) => $$"""{"name":"{{name}}","vm-state-size":{{state}},"date-sec":172800}""";
        var point = Row($"lms-{id:N}", 0);
        var data = GuestSnapshots.Points($"{{\"snapshots\":[{point}]}}");
        Assert.Equal(id, Assert.Single(data).Id);
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(172800), data[0].Created);
        foreach (var bad in new[] { Row("other", 0), Row($"lms-{id:N}", 40), $"{point},{point}", Row("lms-../foo", 0) })
            Assert.Throws<InvalidOperationException>(() => GuestSnapshots.Points($"{{\"snapshots\":[{bad}]}}"));
    }
}
