// Copyright (c) 2026 LMS Developer. See LICENSE.md.
using LinuxMadeSane.Core.Abstractions;
using LinuxMadeSane.Core.Models.RdpOptimizer;
using LinuxMadeSane.Infrastructure.Persistence;
using LinuxMadeSane.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;

namespace LinuxMadeSane.Tests;

public class CaddyWatchdogTests
{
    [Theory]
    [InlineData("inactive", true, 1)]
    [InlineData("failed", true, 1)]
    [InlineData("active", true, 0)]
    [InlineData("inactive", false, 0)]
    [InlineData("blocked", true, 1)]
    [InlineData("still-inactive", true, 1)]
    [InlineData("unknown", true, 0)]
    public async Task SavingCaddyRecoveryOnlyStartsStoppedService(string state, bool enabled, int count)
    {
        await using var db = new LinuxMadeSaneDbContext(new DbContextOptionsBuilder<LinuxMadeSaneDbContext>()
            .UseSqlite("Data Source=:memory:").Options);
        await db.Database.OpenConnectionAsync();
        await db.Database.EnsureCreatedAsync();
        var runner = new Runner(state);
        var watchdog = new ServiceWatchdog(db, new Admin(), runner);
        var policy = new ServiceWatchdogPolicy("caddy.service", enabled);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => new ServiceWatchdog(db, null, runner).SaveAsync(policy));
        await watchdog.SaveAsync(policy with { UnitName = "unrelated.service" });
        Assert.Empty(runner.Commands);
        if (state is "blocked" or "still-inactive" or "unknown")
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() => watchdog.SaveAsync(policy));
            Assert.Contains("Could not confirm", (await watchdog.GetAsync(policy.UnitName)).Message);
        }
        else await watchdog.SaveAsync(policy);
        Assert.Equal(enabled, (await watchdog.GetAsync(policy.UnitName)).Policy.Enabled);
        Assert.Equal(count, runner.Commands.Count(c => c == "start"));
        if (!enabled) Assert.Empty(runner.Commands);
    }

    private sealed class Admin : IHostAdministrationContext
    {
        public Task<Guid?> GetAdministratorIdAsync(CancellationToken token = default) => Task.FromResult<Guid?>(Guid.Empty);
    }

    private sealed class Runner(string initial) : ILinuxCommandRunner
    {
        public List<string> Commands { get; } = [];
        public Task<LinuxCommandResult> RunAsync(LinuxCommandRequest request, bool dryRun, CancellationToken cancellationToken = default)
        {
            Assert.Equal("systemctl", request.FileName);
            var verb = request.Arguments.First();
            Assert.Contains(verb, new[] { "is-active", "start" });
            Assert.Equal("caddy.service", request.Arguments.Single(a => a != verb));
            Assert.Equal(verb == "start", request.RequiresSudo);
            Commands.Add(verb);
            var state = initial is "blocked" or "still-inactive" ? "inactive" : Commands.Contains("start") ? "active" : initial;
            var exit = verb == "start" ? (initial == "blocked" ? 1 : 0) : (state == "active" ? 0 : 3);
            return Task.FromResult(new LinuxCommandResult(verb, exit, state, "", default, default, false));
        }
    }
}
