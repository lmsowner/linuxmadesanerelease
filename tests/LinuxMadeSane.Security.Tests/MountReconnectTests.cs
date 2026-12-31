// Copyright (c) 2026 LMS Developer. See LICENSE.md.
using LinuxMadeSane.Application.Contracts.Shares;

namespace LinuxMadeSane.Tests.Infrastructure;

public sealed class MountReconnectTests
{
    [Fact]
    public void NamesEveryFailedMountWithoutExposingCommandOutput()
    {
        var missing = MountReconnectFailure.From("//nas/backup", "/mnt/backup",
            new InvalidOperationException("This mount's saved credentials file is missing. password=secret"));
        var denied = MountReconnectFailure.From("home:/data", "/mnt/home",
            new IOException("Permission denied password=secret"));
        var text = MountReconnectFailure.Status(0, [missing, denied]);
        Assert.Contains("//nas/backup → /mnt/backup", text);
        Assert.Contains("Edit mount", text);
        Assert.Contains("home:/data → /mnt/home", text);
        Assert.Contains("Access was denied", text);
        Assert.DoesNotContain("secret", text);
        Assert.DoesNotContain("Reconnected 0", text);
        Assert.Contains("Reconnected one saved mount.", MountReconnectFailure.Status(1, [missing]));
    }
}
