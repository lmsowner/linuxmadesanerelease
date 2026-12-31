// Copyright (c) 2026 LMS Developer. See LICENSE.
using LinuxMadeSane.Application.Vulnerabilities;
using LinuxMadeSane.Core.Abstractions;
using LinuxMadeSane.Core.Models.RdpOptimizer;
using LinuxMadeSane.Core.Models.Vulnerabilities;
using LinuxMadeSane.Infrastructure.Persistence;
using LinuxMadeSane.Infrastructure.Services.Vulnerabilities;
using LinuxMadeSane.Web.Services;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

public class LocalScannerTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task LeavePortalWithoutPortalClient(bool installed)
    {
        var db = $"Data Source={Guid.NewGuid():N};Mode=Memory;Cache=Shared;Pooling=False";
        await using var keeper = new SqliteConnection(db);
        await keeper.OpenAsync();
        await using var services = new ServiceCollection()
            .AddDbContext<LinuxMadeSaneDbContext>(o => o.UseSqlite(db))
            .AddScoped<VulnerabilityStore>().AddSingleton<IOsPackageInventorySource, Inventory>()
            .BuildServiceProvider();
        var settings = new VulnerabilitySettings(VulnerabilityScanMode.Portal, false, 48, 18, false);
        using (var scope = services.CreateScope())
        {
            await scope.ServiceProvider.GetRequiredService<LinuxMadeSaneDbContext>().Database.EnsureCreatedAsync();
            await scope.ServiceProvider.GetRequiredService<VulnerabilityStore>().WriteAsync(VulnerabilityStore.Empty with
            {
                Settings = settings, Installed = !installed, Version = "portal", Error = "Quota exceeded"
            });
        }
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var config = new ConfigurationManager { ["DataProtection:KeyDirectory"] = Path.Combine(root.FullName, "keys") };
            VulnerabilityCoordinator Create() => new(services.GetRequiredService<IServiceScopeFactory>(),
                new TrivyEngine(new FakeRunner(installed), _ => false), config, null!, NullLogger<VulnerabilityCoordinator>.Instance, () => 8L<<30);
            using var scanner = Create();
            await scanner.UseLocalAsync();
            using var restarted = Create();
            var local = await restarted.GetStatusAsync();
            Assert.Equal(settings with { Mode = VulnerabilityScanMode.Local }, local.Settings);
            Assert.Null(local.Error);
            Assert.Equal(installed, local.Installed);
            Assert.Equal(installed ? "fixture" : "", local.Version);
            await Assert.ThrowsAsync<InvalidOperationException>(() => restarted.RequestScanForModeAsync(VulnerabilityScanMode.Portal));
            if (!installed) return;
            var id = await restarted.RequestScanForModeAsync(VulnerabilityScanMode.Local);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            while ((await restarted.GetStatusAsync()).Running) await Task.Delay(10, timeout.Token);
            var result = await restarted.GetStatusAsync();
            Assert.Null(result.Error);
            Assert.Equal(id, result.Latest?.ScanId);
            Assert.Equal(VulnerabilityScanMode.Local, result.Latest?.Mode);
        }
        finally { root.Delete(true); }
    }

    sealed class Inventory : IOsPackageInventorySource
    {
        public Task<OsPackageInventory> CollectAsync(CancellationToken token) => Task.FromResult(
            new OsPackageInventory("ubuntu","24.04",DateTimeOffset.UtcNow,[new("fixture","1","all","fixture","1")]));
    }

    sealed class FakeRunner(bool installed) : ILinuxCommandRunner
    {
        public Task<LinuxCommandResult> RunAsync(LinuxCommandRequest request, bool dryRun, CancellationToken cancellationToken)
        {
            var args = request.Arguments.ToList();
            if (args.Contains("--output"))
                File.WriteAllText(args[args.IndexOf("--output")+1],
                    """{"Metadata":{"OS":{"Family":"ubuntu","Name":"24.04"}},"Results":[{"Class":"os-pkgs","Type":"ubuntu","Target":"fixture (ubuntu 24.04)","Vulnerabilities":[]}]}""");
            var output = request.FileName == "/bin/sh" ? "/fixture/trivy" : """{"Version":"fixture"}""";
            return Task.FromResult(new LinuxCommandResult("",installed ? 0 : 1,output,"",DateTimeOffset.UtcNow,DateTimeOffset.UtcNow,false));
        }
    }
}
