// Copyright (c) 2026 LMS Developer. See LICENSE.md.
using LinuxMadeSane.Application.Services;
using LinuxMadeSane.Core.Abstractions;
using LinuxMadeSane.Core.Models.RdpOptimizer;
using LinuxMadeSane.Infrastructure.Persistence;
using LinuxMadeSane.Infrastructure.Persistence.Entities;
using LinuxMadeSane.Infrastructure.Services;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace LinuxMadeSane.Tests;

public class CaddyRevisionTests
{
    private sealed class Installed : IPackageManagementService
    {
        public Task<IReadOnlyList<PackageState>> InspectAsync(IReadOnlyList<string> names, CancellationToken token = default) =>
            Task.FromResult<IReadOnlyList<PackageState>>([new("caddy", true, "fixture", "")]);
        public Task<IReadOnlyList<OperationLogEntry>> ApplyActionsAsync(IReadOnlyList<PackageAction> actions, bool dryRun,
            CancellationToken token = default) => throw new NotSupportedException();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StaleEditorCannotOverwriteChangesOrRecreateADeletedRoute(bool removed)
    {
        using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = new LinuxMadeSaneDbContext(new DbContextOptionsBuilder<LinuxMadeSaneDbContext>()
            .UseSqlite(connection).Options);
        await db.Database.ExecuteSqlRawAsync("""
            CREATE TABLE caddy_proxy_routes (Id TEXT PRIMARY KEY, Name TEXT, RouteKind INTEGER, Hostname TEXT,
                UpstreamUrl TEXT, SourceIp TEXT, SourcePort INTEGER, DestinationIp TEXT, DestinationPort INTEGER,
                DestinationScheme INTEGER, RewriteSecureCookiesForHttp INTEGER, Description TEXT, EnableTls INTEGER,
                KeyExchangePolicy INTEGER, CreatedAtUtc TEXT, UpdatedAtUtc TEXT);
            """);
        var id = Guid.NewGuid();
        var updated = DateTimeOffset.UtcNow;
        db.CaddyProxyRoutes.Add(new CaddyProxyRouteEntity
        {
            Id = id, Name = "Original", UpdatedAtUtc = updated,
            Hostname = "fixture.example.org", UpstreamUrl = "http://127.0.0.1:8090"
        });
        await db.SaveChangesAsync();
        var store = new SqliteCaddyIntegrationDataService(db, new Installed(), null!, null!);
        var service = new CaddyIntegrationService(store);
        var editor = await service.GetEditorAsync(id);
        Assert.Equal(updated, editor.ExpectedUpdatedAtUtc);
        if (removed) await db.CaddyProxyRoutes.ExecuteDeleteAsync();
        else await db.CaddyProxyRoutes.ExecuteUpdateAsync(s => s.SetProperty(x => x.UpdatedAtUtc, updated.AddMinutes(1))
            .SetProperty(x => x.Name, "Another session"));
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => service.SaveRouteAsync(editor));
        Assert.Contains("changed or was removed", error.Message);
        Assert.Equal(removed ? null : "Another session", (await store.GetRouteAsync(id))?.Name);
    }
}
