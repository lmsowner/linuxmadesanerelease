// Copyright (c) 2026 LMS Developer. See LICENSE.md.
using LinuxMadeSane.Core.Abstractions;
using LinuxMadeSane.Core.Models.RdpOptimizer;
using LinuxMadeSane.Web.Services.Virtualisation;

namespace LinuxMadeSane.Tests.Security;

public sealed class VirtualSetupFailureTests
{
    private sealed class Host(string fail) : ILinuxCommandRunner
    {
        public List<LinuxCommandRequest> Requests { get; } = [];
        public Task<LinuxCommandResult> RunAsync(LinuxCommandRequest request, bool dryRun, CancellationToken cancellationToken = default)
        {
            Requests.Add(request);
            var output = request.FileName switch
            {
                "apt-get" => "Inst ipxe-qemu (1)\nConf ipxe-qemu (1)",
                "virsh" => "<capabilities><domain type='kvm'/></capabilities>",
                "realpath" => "/var/lib/libvirt/images/lms-catalogue",
                _ => ""
            };
            return Task.FromResult(new LinuxCommandResult("", request.FileName == fail ? 1 : 0, output,
                "redacted detail", default, default, false));
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(42)]
    public async Task ActivationRequiresWorkerVerificationAndReportsRollback(int code)
    {
        var worker = new Worker(code);
        var change = new VirtualSetup(worker).ExecuteAsync(VirtualOperationTests.Host, default);
        if (code == 0) await change;
        else
        {
            var error = await Assert.ThrowsAsync<InvalidOperationException>(() => change);
            Assert.Equal(code == 42, error.Message.Contains("restored"));
        }
    }

    [Theory]
    [InlineData("prepare", "Step 1 of 5")]
    [InlineData("packages", "Step 2 of 5")]
    [InlineData("service", "Step 3 of 5")]
    [InlineData("guest", "Step 4 of 5")]
    [InlineData("disk", "Step 5 of 5")]
    [InlineData("restore", "Restoring")]
    [InlineData("unexpected output", "Waiting")]
    public void SetupUsesOnlyRecognisedWorkerStages(string stage, string expected) =>
        Assert.Contains(expected, VirtualSetup.DescribeStage(stage));

    private sealed class Worker(int code) : ILinuxCommandRunner
    {
        public Task<LinuxCommandResult> RunAsync(LinuxCommandRequest command, bool dryRun, CancellationToken cancellationToken = default)
        {
            Assert.Equal("systemd-run", command.FileName);
            Assert.True(command.RequiresSudo);
            Assert.Contains("--wait", command.Arguments);
            Assert.Contains("--property=RuntimeDirectory=lms-virtualisation-setup", command.Arguments);
            foreach (string id in new[] { "prepare", "packages", "service", "guest", "disk", "restore" })
                Assert.Contains(command.Arguments, a => a.Contains($"stage(\"{id}\")"));
            Assert.Contains("--unit=lms-virtualisation-setup", command.Arguments);
            Assert.Contains(command.Arguments, a => a.Contains("--autodestroy") && a.Contains("restore(before"));
            return Task.FromResult(new LinuxCommandResult("", code, "", "", default, default, false));
        }
    }

    [Fact]
    public async Task ReviewOnlySimulatesAndExplainsDefaultNat()
    {
        var host = new Host("");
        var setup = new VirtualSetup(host);
        var summary = await setup.ReviewAsync(VirtualOperationTests.Host, default);
        var preview = Assert.Single(host.Requests);
        Assert.Equal("apt-get", preview.FileName);
        Assert.Contains("--simulate", preview.Arguments);
        Assert.DoesNotContain("-y", preview.Arguments);
        Assert.Contains("ipxe-qemu", summary);
        Assert.Contains("192.168.122.0/24", summary);
        Assert.Contains("restores service settings", summary);
        await setup.ExecuteAsync(VirtualOperationTests.Host, default);
        Assert.Equal(preview.Arguments.Skip(5), host.Requests[1].Arguments.TakeLast(preview.Arguments.Count - 5));
    }
}
