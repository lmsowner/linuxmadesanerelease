// Copyright (c) 2026 LMS Developer. See LICENSE.md.
using System.Text.Json;
using LinuxMadeSane.Application.Contracts.HomeLab;
using LinuxMadeSane.Core.Abstractions;
using LinuxMadeSane.Core.Models.RdpOptimizer;
using LinuxMadeSane.Infrastructure.Persistence;
using LinuxMadeSane.Infrastructure.Persistence.Entities;
using LinuxMadeSane.Infrastructure.Services;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

public sealed class HomeLabImageUpdateTests
{
    [Theory]
    [InlineData("same", true)]
    [InlineData("download failed", false)]
    [InlineData("invalid image", false)]
    [InlineData("create failed", false)]
    [InlineData("updated", true)]
    public async Task RecipeRefreshPreservesTheInstalledChannel(string scenario, bool success)
    {
        using var connection = new SqliteConnection("Data Source=:memory:;Foreign Keys=False");
        await connection.OpenAsync();
        await using var db = new LinuxMadeSaneDbContext(new DbContextOptionsBuilder<LinuxMadeSaneDbContext>()
            .UseSqlite(connection).Options);
        await db.Database.EnsureCreatedAsync();
        var app = new HomeLabInstallationEntity
        {
            Id = Guid.NewGuid(), DeploymentId = Guid.NewGuid(), AppId = "jellyfin", DisplayName = "Test media",
            ContainerName = "lms-test-media", NetworkName = "testnet", Image = "example/media:stable",
            PortMappingsJson = """[{"name":"web","containerPort":8096,"hostPort":50123,"hostIp":"127.0.0.1"}]"""
        };
        var routes = new HomeLabRouteBindingTests.Routes();
        app.CaddyRouteId = routes.Route.Id;
        app.CaddySourcePort = 8096;
        db.HomeLabInstallations.Add(app);
        await db.SaveChangesAsync();
        var docker = new Docker(app, scenario);
        var service = new HomeLabService(db, docker, null!, null!, routes, null!, null!, administration: new HomeLabRouteBindingTests.Admin());
        if (scenario == "create failed")
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() => service.ExecuteAsync(app.Id, HomeLabLifecycleAction.Update));
        }
        else
        {
            var result = await service.ExecuteAsync(app.Id, HomeLabLifecycleAction.Update);
            Assert.Equal(success, result.Succeeded);
        }
        Assert.Equal("example/media:stable", app.Image);
        Assert.Contains("pull example/media:stable", docker.Calls);
        if (scenario is "same" or "download failed" or "invalid image")
        {
            Assert.DoesNotContain(docker.Calls, c => c.StartsWith("stop ") || c.StartsWith("rm ") || c.StartsWith("run "));
            return;
        }
        Assert.Contains(docker.Calls, c => c.StartsWith("run ") && c.Contains(Docker.Candidate));
        if (scenario == "create failed")
        {
            Assert.Contains($"rename {Docker.Original} lms-test-media", docker.Calls);
            Assert.Contains($"start {Docker.Original}", docker.Calls);
            Assert.DoesNotContain($"rm {Docker.Original}", docker.Calls);
        }
        else Assert.Contains($"rm {Docker.Original}", docker.Calls);
    }

    private sealed class Docker(HomeLabInstallationEntity app, string scenario) : ILinuxCommandRunner
    {
        public static readonly string Original = new string('c', 64);
        public static readonly string Candidate = "sha256:" + new string('b', 64);
        private string? replacement;
        public List<string> Calls { get; } = [];

        public Task<LinuxCommandResult> RunAsync(LinuxCommandRequest request, bool dryRun, CancellationToken cancellationToken)
        {
            var args = request.Arguments;
            Calls.Add(string.Join(" ", args));
            var output = "";
            var code = 0;
            switch (args[0])
            {
                case "inspect":
                    var labels = new Dictionary<string,string> { ["com.linuxmadesane.homelab.deployment"] = app.DeploymentId.ToString() };
                    if (replacement != null) labels["com.linuxmadesane.port-edit"] = replacement;
                    output = JsonSerializer.Serialize(new {
                        Id = replacement == null ? Original : new string('d', 64),
                        Image = replacement != null || scenario == "same" ? Candidate : "old",
                        Config = new { Labels = labels }, State = new { Running = true, Status = "running" },
                        NetworkSettings = new { Ports = new Dictionary<string,object> {
                            ["8096/tcp"] = new[] { new { HostIp = "127.0.0.1", HostPort = "50123" } } } }
                    });
                    break;
                case "pull":
                    if (scenario == "download failed") code = 1;
                    break;
                case "image":
                    output = scenario == "invalid image" ? "" : Candidate;
                    break;
                case "run":
                    if (scenario == "create failed") code = 1;
                    else replacement = args.Single(a => a.StartsWith("com.linuxmadesane.port-edit=")).Split('=')[1];
                    break;
            }
            return Task.FromResult(new LinuxCommandResult("", code, output, "", DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, false));
        }
    }
}
