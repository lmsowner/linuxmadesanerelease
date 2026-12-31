// Copyright (c) 2026 LMS Developer. See LICENSE.md.
using System.Text.Json;
using LinuxMadeSane.Core.Abstractions;
using LinuxMadeSane.Core.Models.RdpOptimizer;
using LinuxMadeSane.Web.Services.Virtualisation;

namespace LinuxMadeSane.Tests.Security;

public sealed partial class VirtualProvisionTests
{
    [Fact]
    public async Task ExpiryOnlyAppliesToVerifiedDownloadsAndSurvivesRestart()
    {
        var runner = new Runner();
        var image = Provisioner.Ubuntu("x86_64");
        await Service(runner).ImportMediaAsync(Host, new(image.Id), Id, default);
        var receipt = Assert.Single(runner.Calls, c => c.FileName == "tee" && c.Arguments.Last().EndsWith(Provisioner.ReceiptFile));
        var saved = JsonSerializer.Deserialize<Provisioner.Receipt>(receipt.StandardInputBytes!)!;
        Assert.Equal(Id, saved.DownloadId);
        Assert.Equal(image.Id, saved.ImageId);
        Assert.True(saved.Signed);
        Assert.DoesNotContain("https://", JsonSerializer.Serialize(saved));
        Assert.True(runner.Calls.IndexOf(receipt) > runner.Calls.FindIndex(c => c.FileName == "sha256sum"));
        Assert.True(runner.Calls.IndexOf(receipt) < runner.Calls.FindIndex(c => c.FileName == "mv"));
        var folder = Directory.CreateTempSubdirectory();
        try
        {
            var dir = folder.CreateSubdirectory(image.Id);
            var path = Path.Combine(dir.FullName, Provisioner.ReceiptFile);
            File.WriteAllText(Path.Combine(dir.FullName, image.FileName), "test");
            Assert.Empty(Provisioner.Due(folder.FullName, saved.Saved.AddDays(90)));
            File.WriteAllBytes(path, receipt.StandardInputBytes!);
            Assert.Empty(Provisioner.Due(folder.FullName, saved.Saved.AddDays(30).AddTicks(-1)));
            Assert.Equal(saved, Assert.Single(Provisioner.Due(folder.FullName, saved.Saved.AddDays(30))));
            File.WriteAllText(path, JsonSerializer.Serialize(saved with { File = "../unsafe" }));
            Assert.Empty(Provisioner.Due(folder.FullName, saved.Saved.AddDays(31)));
            File.WriteAllText(path, "truncated");
            Assert.Empty(Provisioner.Due(folder.FullName, saved.Saved.AddDays(31)));
        }
        finally { folder.Delete(true); }
        var failed = new Runner("checksum");
        await Assert.ThrowsAsync<InvalidOperationException>(() => Service(failed).ImportMediaAsync(Host, new(image.Id), Id, default));
        Assert.DoesNotContain(failed.Calls, c => c.FileName == "tee");
    }

    private sealed class CacheRunner(string scenario) : ILinuxCommandRunner
    {
        public Task<LinuxCommandResult> RunAsync(LinuxCommandRequest request, bool dryRun, CancellationToken token)
        {
            var args = request.Arguments;
            string result;
            if (request.FileName == "stat")
                result = scenario == "alias" ? "1:1\n1:1" : "1:1\n1:2";
            else
            {
                Assert.Equal("virsh", request.FileName);
                Assert.Contains("--readonly", args);
                if (args.Contains("list"))
                    result = (scenario == "snapshot" && args.Contains("--without-snapshot")) || scenario == "empty"
                        ? "" : scenario == "unknown" ? "unknown" : Id.ToString();
                else
                {
                    var file = (scenario == "active" && !args.Contains("--inactive")) ||
                        (scenario == "persisted" && args.Contains("--inactive")) ? "/cache/a.iso" : "/vm/disk";
                    var extra = scenario == "backing" ? "<backingStore><source file='/other'/></backingStore>" : "";
                    result = scenario == "broken" ? "<error>" :
                        $"<domain><uuid>{Id}</uuid><devices><disk type='file'><source file='{file}'/>{extra}</disk></devices></domain>";
                }
            }
            return Task.FromResult(new LinuxCommandResult("", scenario == "failure" ? 1 : 0, result, "", default, default, false));
        }
    }

    [Theory]
    [InlineData("active")]
    [InlineData("persisted")]
    [InlineData("alias")]
    [InlineData("backing")]
    [InlineData("broken")]
    [InlineData("snapshot")]
    [InlineData("unknown")]
    [InlineData("failure")]
    public async Task KeepMediaInUseOrWhenStateIsUncertain(string scenario) =>
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            new Provisioner(new CacheRunner(scenario), null!, null!).EnsureUnusedAsync("/cache/a.iso", default));

    [Theory]
    [InlineData("empty")]
    [InlineData("independent")]
    public Task StandaloneGuestDisksDoNotPinDownloads(string scenario) =>
        new Provisioner(new CacheRunner(scenario), null!, null!).EnsureUnusedAsync("/cache/a.iso", default);
}
