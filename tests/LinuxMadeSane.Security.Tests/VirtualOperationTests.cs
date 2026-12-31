// Copyright (c) 2026 LMS Developer. See LICENSE.md.
using LinuxMadeSane.Web.Services.Virtualisation;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using System.Text.Json;

namespace LinuxMadeSane.Tests.Security;

public sealed class VirtualOperationTests
{
    internal static HostInventory Host => new("Ubuntu", "ubuntu", "aarch64", true, true, "Unknown",
        4, 8192, 6000, 50, 40, [], [], "", [], [], [], true, [], [], [], [])
        { HostRangesComplete = true, GuestInventoryComplete = true };

    [Fact]
    public void SetupBlocksUnsafePlans()
    {
        Assert.Throws<InvalidOperationException>(() => VirtualSetup.Packages(Host with { Kvm = false }));
        Assert.Throws<InvalidOperationException>(() => VirtualSetup.Packages(Host with { Distribution = "unknown" }));
        Assert.Throws<InvalidOperationException>(() => VirtualSetup.Packages(Host with { HostRangesComplete = false }));
        Assert.Throws<InvalidOperationException>(() => VirtualSetup.Packages(Host with { DockerNetworks = ["192.168.0.0/16"] }));
        Assert.Throws<InvalidOperationException>(() => VirtualSetup.Packages(Host with { FreeGiB = 2 }));
        Assert.Contains("ipxe-qemu", VirtualSetup.Packages(Host));
        Assert.Contains("ovmf", VirtualSetup.Packages(Host with { Architecture = "x86_64" }));
        Assert.Contains("qemu-system-arm", VirtualSetup.Packages(Host));
        Assert.Contains("qemu-utils", VirtualSetup.Preview("Inst qemu-utils (1.0)\nConf qemu-utils (1.0)"));
    }

    [Theory]
    [InlineData("Inst systemd [1.0] (1.1)\nConf systemd (1.1)")]
    [InlineData("Remv docker")]
    [InlineData("Purg ssh")]
    [InlineData("Conf broken (1.0)")]
    public void SetupRejectsUnrelatedPackageChanges(string plan) =>
        Assert.Throws<InvalidOperationException>(() => VirtualSetup.Preview(plan));

    [Fact]
    public async Task JournalExcludesConcurrentChangesAndNeverReplaysAfterRestart()
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var config = new ConfigurationManager();
            config["ConnectionStrings:LinuxMadeSane"] = $"Data Source={dir.FullName}/app.db";
            VirtualJournal Open() => new(config, NullLogger<VirtualJournal>.Instance);
            var job = new VirtualJob(Guid.NewGuid(), Guid.Empty, DateTimeOffset.UtcNow, "test", "plan", "Running", "");
            var pause = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Open().Start(job, update => { update("Verifying disk"); return pause.Task; });
            Assert.Equal("Running", Assert.Single(Open().History()).Status);
            Assert.Null(Open().TryClaimCleanup());
            Assert.Throws<InvalidOperationException>(() => Open().Start(job with { Id = Guid.NewGuid() }, _ => Task.CompletedTask));
            pause.SetException(new InvalidOperationException("Service failed."));
            for (int i = 0; i < 100 && Open().History()[0].Status == "Running"; i++) await Task.Delay(20);
            Assert.Equal("Failed", Open().History()[0].Status);
            Assert.Throws<InvalidOperationException>(() => Open().Start(job, _ => Task.CompletedTask));
            File.WriteAllBytes(Path.Combine(dir.FullName, "virtualisation", $"{job.Id:N}.json"), JsonSerializer.SerializeToUtf8Bytes(job));
            Assert.Equal("Interrupted", Assert.Single(Open().History()).Status);
            Assert.Equal("Interrupted", Assert.Single(Open().History()).Status);
        }
        finally { dir.Delete(true); }
    }
}
