// Copyright (c) 2026 LMS Developer. See LICENSE.md.
using LinuxMadeSane.Core.Abstractions;
using LinuxMadeSane.Core.Models.RdpOptimizer;
using LinuxMadeSane.Infrastructure.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace LinuxMadeSane.Tests.Security;

public sealed class LegacyStorageTests
{
    [Fact]
    public async Task StartupPreservesReleaseLocalKeysWithoutSudoOrOverwritingNewerData()
    {
        if (!OperatingSystem.IsLinux()) return;
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var current = root.CreateSubdirectory("releases/stable");
            var tools = current.CreateSubdirectory("tools");
            var data = root.CreateSubdirectory("persistent");
            const string script = "migrate-persistent-storage.py";
            File.Copy(Path.Combine(AppContext.BaseDirectory, script), Path.Combine(tools.FullName, script));
            var previous = root.CreateSubdirectory("releases/legacy/data/share-mounts/sshfs-keys");
            var original = Path.Combine(previous.FullName, "example.key");
            File.WriteAllText(original, "synthetic");
            var runner = new UnprivilegedRunner();
            await using var services = new ServiceCollection()
                .AddSingleton<ILinuxCommandRunner>(runner).BuildServiceProvider();
            var migration = new PersistentStorageMigrationHostedService(
                services.GetRequiredService<IServiceScopeFactory>(),
                new(data.FullName, current.FullName, $"Data Source={data.FullName}/linuxmadesane.db"),
                NullLogger<PersistentStorageMigrationHostedService>.Instance);
            await migration.StartAsync(default);
            var key = Path.Combine(data.FullName, "share-mounts/sshfs-keys/example.key");
            Assert.Equal("synthetic", File.ReadAllText(key));
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(key));
            File.WriteAllText(key, "rotated");
            await migration.StartAsync(default);
            Assert.Equal(2, runner.SuccessfulRuns);
            Assert.Equal("rotated", File.ReadAllText(key));
            Assert.Equal("synthetic", File.ReadAllText(original));
        }
        finally { root.Delete(true); }
    }

    private sealed class UnprivilegedRunner : ILinuxCommandRunner
    {
        public int SuccessfulRuns { get; private set; }
        public async Task<LinuxCommandResult> RunAsync(LinuxCommandRequest request, bool dryRun,
            CancellationToken cancellationToken = default)
        {
            if (request.RequiresSudo) throw new InvalidOperationException("No sudo in this fixture");
            var result = await new LinuxCommandRunner(NullLogger<LinuxCommandRunner>.Instance)
                .RunAsync(request, dryRun, cancellationToken);
            if (result.ExitCode == 0) SuccessfulRuns++;
            return result;
        }
    }
}
