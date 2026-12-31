// Copyright (c) 2026 LMS Developer. See LICENSE.md.
using System.Diagnostics;
using LinuxMadeSane.Core.Abstractions;
using LinuxMadeSane.Core.Models.RdpOptimizer;
using LinuxMadeSane.Web.Services.Virtualisation;
using Microsoft.Extensions.Logging.Abstractions;

namespace LinuxMadeSane.Tests.Security;

public sealed class VirtualSerialConsoleTests
{
    private readonly Guid guest = Guid.NewGuid();
    private readonly Guid handle = Guid.NewGuid();

    private sealed class Access : IHostAdministrationContext
    {
        public Guid? Actor = Guid.NewGuid();
        public Task<Guid?> GetAdministratorIdAsync(CancellationToken token = default) => Task.FromResult(Actor);
    }

    private sealed class Runner(string xml) : ILinuxCommandRunner
    {
        public int Calls;
        public Task<LinuxCommandResult> RunAsync(LinuxCommandRequest request, bool dryRun, CancellationToken token = default)
        {
            Calls++;
            Assert.Equal("virsh", request.FileName);
            Assert.Equal(["--readonly", "--connect", "qemu:///system", "dumpxml"], request.Arguments.Take(4));
            return Task.FromResult(new LinuxCommandResult("virsh", 0, xml, "", default, default, false));
        }
    }

    private string GuestXml => $"""
        <domain id='3'><uuid>{guest}</uuid>
        <metadata><managed xmlns='urn:linuxmadesane:virtualisation:1'/></metadata>
        <devices><console type='pty'/></devices></domain>
        """;

    private static VirtualSerialConsole Console(Runner runner, Access access) =>
        new(runner, access, NullLogger<VirtualSerialConsole>.Instance);

    [Fact]
    public async Task DenyAnonymousOrRevokedAdmissionBeforeOpeningAnyDevice()
    {
        var runner = new Runner(GuestXml);
        foreach (var actor in new Guid?[] { null, Guid.Empty })
        {
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
                Console(runner, new Access { Actor = actor }).RunAsync(handle, guest, (_, _) => Task.CompletedTask,
                    default, _ => throw new Exception("Unexpected process"), TimeSpan.FromSeconds(5)));
        }
        Assert.Equal(0, runner.Calls);
    }

    [Fact]
    public async Task DenyWrongUnmanagedStoppedOrNonPtyMachines()
    {
        foreach (var xml in new[] { GuestXml.Replace(guest.ToString(), Guid.NewGuid().ToString()),
            GuestXml.Replace("managed", "unmanaged"), GuestXml.Replace(" id='3'", ""), GuestXml.Replace("pty", "tcp") })
        {
            var runner = new Runner(xml);
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                Console(runner, new Access()).RunAsync(handle, guest, (_, _) => Task.CompletedTask,
                    default, _ => throw new Exception("Unexpected process"), TimeSpan.FromSeconds(5)));
            Assert.Equal(1, runner.Calls);
        }
    }

    [Fact]
    public void FixedPtyInvocationDoesNotWriteTranscriptsOrStealAnotherConsole()
    {
        var info = VirtualSerialConsole.Terminal(guest);
        Assert.Equal("/usr/bin/script", info.FileName);
        Assert.Equal("/dev/null", info.ArgumentList.Last());
        Assert.Contains("qemu:///system console \"$LMS_GUEST\" --safe", info.ArgumentList[^2]);
        Assert.DoesNotContain("--force", info.ArgumentList[^2]);
        Assert.Equal(guest.ToString(), info.Environment["LMS_GUEST"]);
        Assert.False(info.UseShellExecute);
    }

    private static Process Echo(ProcessStartInfo info)
    {
        info.ArgumentList.Clear();
        info.FileName = "/bin/cat";
        return Process.Start(info)!;
    }

    [Fact]
    public async Task DisconnectSendsVirshEscapeBeforeClosingThePty()
    {
        if (!OperatingSystem.IsLinux()) return;
        var service = Console(new Runner(GuestXml), new Access());
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var exit = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        Process Start(ProcessStartInfo info)
        {
            info.ArgumentList.Clear();
            info.FileName = "/bin/sh";
            info.ArgumentList.Add("-c");
            info.ArgumentList.Add("echo ready; test \"$(od -An -tu1 -N1 | tr -d ' ')\" = 29");
            var process = Process.Start(info)!;
            process.Exited += (_, _) => exit.TrySetResult(process.ExitCode);
            process.EnableRaisingEvents = true;
            return process;
        }
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var session = service.RunAsync(handle, guest, (_, _) => { ready.TrySetResult(); return Task.CompletedTask; },
            limit.Token, Start, TimeSpan.FromMinutes(10));
        await ready.Task.WaitAsync(limit.Token);
        await service.OnConnectionDownAsync(null!, default);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => session);
        Assert.Equal(0, await exit.Task.WaitAsync(limit.Token));
    }

    [Theory]
    [InlineData("revoked")]
    [InlineData("disconnected")]
    [InlineData("expired")]
    public async Task EchoIsSessionBoundAndClosesOnRevocationDisconnectOrExpiry(string end)
    {
        if (OperatingSystem.IsWindows()) return;
        var auth = new Access();
        var service = Console(new Runner(GuestXml), auth);
        var response = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var session = service.RunAsync(handle, guest, (chunk, _) => { response.TrySetResult(chunk); return Task.CompletedTask; },
            timeout.Token, Echo, end == "expired" ? TimeSpan.FromSeconds(1) : TimeSpan.FromMinutes(10));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.RunAsync(Guid.NewGuid(), guest, (_, _) => Task.CompletedTask, timeout.Token, Echo, TimeSpan.FromSeconds(5)));
        await service.InputAsync(Guid.NewGuid(), "wrong-session");
        await service.InputAsync(handle, "hello");
        Assert.Equal("hello", await response.Task.WaitAsync(timeout.Token));
        if (end == "revoked")
        {
            auth.Actor = null;
            await service.InputAsync(handle, "revoked");
        }
        if (end == "disconnected") await service.OnConnectionDownAsync(null!, default);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => session);
        Assert.False(timeout.IsCancellationRequested);
    }
}
