// Copyright (c) 2026 LMS Developer. All rights reserved.
// Applicable licence and release scope: see LICENSE.md for details.

using System.Text.Json;
using LinuxMadeSane.Application.Services;
using LinuxMadeSane.Core.Models;
using LinuxMadeSane.Core.Abstractions;
using LinuxMadeSane.Core.Models.RdpOptimizer;
using LinuxMadeSane.Infrastructure.Services;
using LinuxMadeSane.Web.Services;
using Microsoft.Extensions.Logging.Abstractions;

namespace LinuxMadeSane.Tests.Web;

public class ConsoleAccessTests
{
    private readonly SecurityClient client = new("192.0.2.5", Guid.NewGuid(), 1, DateTimeOffset.UtcNow);
    private readonly SecurityRecommendation item = new("SSH", "", "", SecurityStep.Root);

    [Theory]
    [InlineData(1234567, "@1700000000.123457")]
    [InlineData(9999999, "@1700000001.000000")]
    public void LoginBoundaryDoesNotDiscardFreshLoginsWithinTheSameSecond(int ticks, string expected)
    {
        var since = DateTimeOffset.FromUnixTimeSeconds(1700000000).AddTicks(ticks);
        Assert.Equal(expected, LocalSshAdminService.JournalAfter(since));
    }

    [Fact]
    public async Task EveryStepRejectsMissingOrUnverifiedConsoleBeforeLookingAtHostSettings()
    {
        var trials = new SecurityTrials(null!, null!, null!, null!, null!);
        foreach (var step in Enum.GetValues<SecurityStep>())
        {
            var change = item with { Step = step };
            foreach (var check in new SecurityTrials.ConsoleCheck?[] { null, new(change, client, "admin") })
                await Assert.ThrowsAsync<InvalidOperationException>(() =>
                    trials.StartAsync(change, client, "admin", check, [], "", [], default));
        }
    }

    [Fact]
    public async Task ProofBoundToConsoleActionAccountAndCircuitAndConsumedOnce()
    {
        var check = new SecurityTrials.ConsoleCheck(item, client, "admin");
        var runner = new Evidence(check.Code);
        using var ssh = Service(runner);
        await new SecurityTrials(null!, ssh, null!, null!, null!).VerifyAsync(check, default);
        Assert.True(check.Verified);
        Assert.Throws<InvalidOperationException>(() => check.Consume(item with { Step = SecurityStep.Keys }, client, "admin"));
        Assert.Throws<InvalidOperationException>(() => check.Consume(item, client with { Opened = client.Opened.AddSeconds(1) }, "admin"));
        Assert.Throws<InvalidOperationException>(() => check.Consume(item, client, "other"));
        var proof = check.Consume(item, client, "admin");
        Assert.Equal("192.0.2.9", proof.Address.ToString());
        Assert.Throws<InvalidOperationException>(() => check.Consume(item, client, "admin"));
        await ssh.RequireLiveConsoleAsync(proof, default);
        runner.Session = runner.Session.Replace("Leader=42", "Leader=43");
        await Assert.ThrowsAsync<InvalidOperationException>(() => ssh.RequireLiveConsoleAsync(proof, default));
        runner.Session = "";
        await Assert.ThrowsAsync<InvalidOperationException>(() => ssh.RequireLiveConsoleAsync(proof, default));
    }

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    [Fact]
    public void UnconfirmedSignInTestRestoresPersistedPolicyAtDeadline()
    {
        var clock = new Clock();
        var networks = new TrustedNetworkAccessTrialService(clock);
        var now = clock.Now;
        var rule = new TrustedNetworkEntry(Guid.NewGuid(), "LAN", client.Address, "", true, true, false, false, now, now);
        var trial = networks.Begin([rule with { IsAuthenticationEnabled = true }], "test", TimeSpan.FromMinutes(2));
        var active = new SecurityTrial(trial.Id, SecurityStep.SignIn, "test", client, now, trial.ExpiresAtUtc, "admin", rule);
        Assert.NotNull(active.VerificationProblem(client, now));
        Assert.True(networks.GetEffectiveEntries([rule]).Single().IsAuthenticationEnabled);
        clock.Now = trial.ExpiresAtUtc;
        Assert.NotNull(active.VerificationProblem(client with { Opened = now.AddSeconds(1), SignedIn = now.ToUnixTimeSeconds()+1 }, clock.Now));
        Assert.Equal(rule, networks.GetEffectiveEntries([rule]).Single());
        Assert.Null(networks.GetActive());
    }

    [Theory]
    [InlineData("expired")]
    [InlineData("wrong-code")]
    [InlineData("wrong-pid")]
    [InlineData("different-session")]
    [InlineData("no-tty")]
    [InlineData("no-pam")]
    [InlineData("closed")]
    [InlineData("different-user")]
    [InlineData("local")]
    [InlineData("password")]
    public async Task RejectsInsufficientEvidence(string fault)
    {
        var code = Guid.NewGuid();
        var runner = new Evidence(code);
        var since = DateTimeOffset.UtcNow.AddSeconds(-10);
        switch (fault)
        {
            case "expired": since = since.AddMinutes(-3); break;
            case "wrong-code": code = Guid.NewGuid(); break;
            case "wrong-pid": runner.Pid = "78"; break;
            case "different-session": runner.Id = "11"; break;
            case "no-tty": runner.Tty = "unknown"; break;
            case "no-pam": runner.Pam = "authentication failure"; break;
            case "closed": runner.Session = runner.Session.Replace("Active=yes", "Active=no"); break;
            case "different-user": runner.Session = runner.Session.Replace("admin", "other"); break;
            case "local": runner.Session = runner.Session.Replace("192.0.2.9", "127.0.0.1"); break;
            case "password": runner.Method = "password"; break;
        }
        using var ssh = Service(runner);
        await Assert.ThrowsAsync<InvalidOperationException>(() => ssh.VerifyConsoleAsync("admin", code, since, true, default));
    }

    private static LocalSshAdminService Service(Evidence runner) =>
        new(runner, new(Path.GetTempPath()), NullLogger<LocalSshAdminService>.Instance);

    private sealed class Evidence(Guid code) : ILinuxCommandRunner
    {
        public string Session = "Name=admin\nService=sshd\nActive=yes\nRemote=yes\nLeader=42\nRemoteHost=192.0.2.9";
        public string Pam = "pam_unix(sudo:session): session opened for user root(uid=0) by admin(uid=1000)";
        public string Pid = "77", Id = "10", Tty = "/dev/pts/3", Method = "publickey";

        public Task<LinuxCommandResult> RunAsync(LinuxCommandRequest request, bool dryRun, CancellationToken cancellationToken = default)
        {
            var now = DateTimeOffset.UtcNow;
            var output = request.FileName switch
            {
                "loginctl" when request.Arguments.Contains("10") => Session,
                "journalctl" when request.Arguments.Contains("_PID=42") && request.Arguments.Contains("_UID=0") =>
                    $"Accepted {Method} for admin from 192.0.2.9 port 10022 ssh2",
                "journalctl" when request.Arguments.Contains("_EXE=/usr/bin/sudo") =>
                    JsonSerializer.Serialize(new { _SYSTEMD_SESSION = Id, _PID = Pid, MESSAGE = Pam }) + "\n" +
                    JsonSerializer.Serialize(new { _SYSTEMD_SESSION = "10", _PID = "77",
                        MESSAGE = $"admin : TTY={Tty} ; PWD=/home/admin ; USER=root ; COMMAND=/usr/bin/true LMS-{code:N}" }),
                _ => throw new Exception(request.FileName)
            };
            return Task.FromResult(new LinuxCommandResult("test", 0, output, "", now, now, false));
        }
    }
}
