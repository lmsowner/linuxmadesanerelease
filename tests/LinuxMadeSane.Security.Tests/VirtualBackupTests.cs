// Copyright (c) 2026 LMS Developer. See LICENSE.md.
using System.Text;
using System.Xml.Linq;
using LinuxMadeSane.Core.Abstractions;
using LinuxMadeSane.Core.Models.RdpOptimizer;
using LinuxMadeSane.Web.Services.Virtualisation;

namespace LinuxMadeSane.Tests.Security;

public sealed class VirtualBackupTests
{
    private static readonly Guid Original = Guid.NewGuid(), Archive = Guid.NewGuid(), Restored = Guid.NewGuid();
    private static readonly GuestInfo Guest = new(Original, "original", "shut off", "Ubuntu", 2, 1024, 16, 3, [], [], true, true);
    private static readonly HostInventory Host = new("Ubuntu", "ubuntu", "x86_64", true, true, "", 4,
        8192, 6144, 512, 300, [], [], "", [], [], [], true, [Guest], [], [], []) { GuestInventoryComplete = true };
    private static readonly string Source = Provisioner.Definition(
        new("ubuntu", "original", "web", "user", "", "default", 2, 1024, 16, true),
        new("ubuntu", "Ubuntu", "ubuntu.img", new string('a', 64), "x86_64"), Original);

    private sealed class Runner : ILinuxCommandRunner
    {
        public List<LinuxCommandRequest> Calls { get; } = [];
        public string? Failure { get; set; }
        public string? RestoredXml { get; private set; }
        public string? Settings { get; set; }

        public Task<LinuxCommandResult> RunAsync(LinuxCommandRequest request, bool dryRun, CancellationToken cancellationToken = default)
        {
            Assert.False(dryRun);
            Assert.True(request.RequiresSudo);
            Calls.Add(request);
            var args = request.Arguments;
            var result = request.FileName switch
            {
                "stat" => string.Join('\n', Enumerable.Repeat("0:41ed:2", 5).Concat(
                    Enumerable.Repeat(Failure == "shared" ? "0:8180:2" : "0:8180:1", args.Count - 7))),
                "python3" => System.Text.Json.JsonSerializer.Serialize(new { Disks = new[] {
                    new VmDisk(Original.ToString("N"), "Disk", 16, 20, Original, "vda", null, "stable") } }),
                "df" => Failure == "full" ? "Avail\n100000" : "Avail\n214748364800",
                "qemu-img" when args[0] == "info" => Failure == "overlay" ?
                    "{\"virtual-size\":2000,\"backing-filename\":\"shared\"}" : "{\"virtual-size\":2000}",
                "virsh" when args[2] == "list" => Failure == "restarted" ? "" : $"{Original}\n{Restored}",
                "virsh" when args[2] == "dumpxml" => args.Contains(Original.ToString()) ? Source : RestoredXml!,
                "virsh" when args[2] == "define" => RestoredXml = Encoding.UTF8.GetString(request.StandardInputBytes!),
                "sha256sum" => new string(Failure == "corrupt" ? 'b' : 'a', 64),
                "tee" when args[0].EndsWith(".sha256") => "",
                "tee" => Settings = Encoding.UTF8.GetString(request.StandardInputBytes!),
                "cat" when args[^1].EndsWith(".sha256") => new string('a', 64),
                "cat" => Settings!,
                "find" => $"lms-backup-{Original:N}-{Archive:N} 1712123000.00000000\nlms-backup-invalid 123\n",
                _ => ""
            };
            return Task.FromResult(new LinuxCommandResult("", request.Description == Failure ? 1 : 0,
                result, "", DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, false));
        }
    }

    [Fact]
    public async Task ExportAndRecoveryRemainIndependentAfterOriginalIsRemoved()
    {
        var runner = new Runner();
        var service = new BackupPlanner(runner);
        Assert.Contains("shut down", await service.ReviewAsync(new(Original), Host, default));
        Assert.DoesNotContain(runner.Calls, c => c.FileName == "mkdir");
        await service.ExecuteAsync(new(Original), Host, Archive, default);
        Assert.Contains(runner.Calls, c => c.Arguments.Contains("compare"));
        Assert.Contains(runner.Calls, c => c.FileName == "mv" && c.Arguments.Contains("--no-clobber"));
        Assert.NotNull(runner.Settings);
        var entry = Assert.Single(await service.ListAsync(null, default));
        Assert.Equal(Original, entry.GuestId);
        Assert.Equal(Archive, entry.ArchiveId);
        runner.Calls.Clear();
        var target = Host with { Guests = [] };
        var restore = new BackupRequest(Original, Archive, "recovered");
        Assert.Contains("no network", await service.ReviewAsync(restore, target, default));
        await service.ExecuteAsync(restore, target, Restored, default);
        var xml = XElement.Parse(runner.RestoredXml!);
        Assert.Equal(Restored.ToString(), xml.Element("uuid")?.Value);
        Assert.Equal("recovered", xml.Element("name")?.Value);
        Assert.Empty(xml.Descendants("interface"));
        Assert.Single(xml.Descendants("disk"), d => (string?)d.Attribute("device") == "disk");
        var cd = Assert.Single(xml.Descendants("disk"), d => (string?)d.Attribute("device") == "cdrom");
        Assert.Equal(Provisioner.Folder(Restored) + "/seed.iso", (string?)cd.Element("source")?.Attribute("file"));
        Assert.DoesNotContain(Original.ToString("N"), runner.RestoredXml);
        Assert.DoesNotContain(runner.Calls, c => c.Arguments.Any(a => a is "undefine" or "start" or "autostart"));
        Assert.DoesNotContain(runner.Calls, c => c.FileName is "rm" or "rmdir");
    }

    [Fact]
    public async Task PreviousSingleDiskArchivesRemainRestorable()
    {
        var runner = new Runner { Settings = System.Text.Json.JsonSerializer.Serialize(new {
            Original, Archive, Name = "original", Architecture = "x86_64", Os = "Ubuntu",
            Cpu = 2, MemoryMiB = 1024, DiskGiB = 16, Uefi = false, CpuMode = "host-passthrough",
            Agent = true, Serial = true, Sha256 = new string('a',64)
        }) };
        await new BackupPlanner(runner).ExecuteAsync(new(Original, Archive, "legacy"), Host, Restored, default);
        Assert.Single(XElement.Parse(runner.RestoredXml!).Descendants("disk"));
    }

    [Theory]
    [InlineData("shared")]
    [InlineData("overlay")]
    [InlineData("restarted")]
    [InlineData("full")]
    public async Task UnsafeBackupRejectedBeforeWriting(string failure)
    {
        var runner = new Runner { Failure = failure };
        await Assert.ThrowsAsync<InvalidOperationException>(() => new BackupPlanner(runner).ExecuteAsync(new(Original), Host, Archive, default));
        Assert.DoesNotContain(runner.Calls, c => c.FileName == "mkdir");
    }

    [Theory]
    [InlineData("Copy recovery disk")]
    [InlineData("Check recovery disk")]
    [InlineData("Compare recovery disk")]
    [InlineData("Save recovery settings")]
    public async Task FailedExportCannotDamageOriginalOrPublishPartialBackup(string failure)
    {
        var runner = new Runner { Failure = failure };
        await Assert.ThrowsAsync<InvalidOperationException>(() => new BackupPlanner(runner).ExecuteAsync(new(Original), Host, Archive, default));
        Assert.DoesNotContain(runner.Calls, c => c.FileName == "mv");
        var deletion = Assert.Single(runner.Calls, c => c.FileName == "rm");
        Assert.All(deletion.Arguments.Skip(2), path => Assert.StartsWith($"{Provisioner.Storage}/.backup-{Archive:N}/", path));
    }

    [Fact]
    public async Task DamagedOrMismatchedBackupsAndDuplicateNamesNeverCreateMachines()
    {
        var runner = new Runner();
        var service = new BackupPlanner(runner);
        await service.ExecuteAsync(new(Original), Host, Archive, default);
        runner.Calls.Clear();
        var request = new BackupRequest(Original, Archive, "recovered");
        foreach (var invalid in new[] { request with { NewName = "original" }, request with { GuestId = Guid.NewGuid() },
            request with { ArchiveId = Guid.NewGuid() }, request with { NewName = "../escape" } })
            await Assert.ThrowsAsync<InvalidOperationException>(() => service.ExecuteAsync(invalid, Host, Restored, default));
        runner.Failure = "corrupt";
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.ExecuteAsync(request, Host, Restored, default));
        Assert.DoesNotContain(runner.Calls, c => c.FileName == "mkdir");
    }

    [Fact]
    public void RejectsForeignDisksAndExternalDependencies()
    {
        var xml = XElement.Parse(Source);
        BackupPlanner.ValidateSource(xml, Original, Host.Architecture);
        foreach (var item in new[] { "hostdev", "tpm", "filesystem", "disk" })
        {
            var unsafeXml = new XElement(xml);
            unsafeXml.Element("devices")!.Add(new XElement(item));
            Assert.Throws<InvalidOperationException>(() => BackupPlanner.ValidateSource(unsafeXml, Original, Host.Architecture));
        }
        xml.Descendants("disk").First().Element("source")!.SetAttributeValue("file", "/another.qcow2");
        Assert.Throws<InvalidOperationException>(() => BackupPlanner.ValidateSource(xml, Original, Host.Architecture));
    }
}
