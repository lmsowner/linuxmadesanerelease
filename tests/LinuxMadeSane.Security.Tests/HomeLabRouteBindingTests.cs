// Copyright (c) 2026 LMS Developer. See LICENSE.md.
using LinuxMadeSane.Application.Contracts.Caddy;
using LinuxMadeSane.Core.Abstractions;
using LinuxMadeSane.Core.Models.HomeLab;
using LinuxMadeSane.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Data.Sqlite;
using LinuxMadeSane.Application.Interfaces;
using LinuxMadeSane.Core.Enums;
using LinuxMadeSane.Infrastructure.Persistence.Entities;
using LinuxMadeSane.Infrastructure.Services;

public sealed class HomeLabRouteBindingTests
{
    private const string Lan = "192.0.2.51";
    private const string Both = Lan + ", 100.64.12.1";
    private readonly Routes routes = new();
    private readonly HomeLabInstallationEntity app;
    private readonly HomeLabService service;

    public HomeLabRouteBindingTests()
    {
        app = new()
        {
            AppId = "jellyfin", CaddyRouteId = routes.Route.Id, CaddySourcePort = 8096,
            ConfigurationJson = """{"listen-address":"192.0.2.51"}""",
            PortMappingsJson = """[{"name":"web","containerPort":8096,"hostPort":50123,"hostIp":"127.0.0.1"}]"""
        };
        service = new(null!, null!, null!, null!, routes, null!, null!);
    }

    [Theory]
    [InlineData(Both)]
    [InlineData("100.64.12.1")]
    [InlineData("127.0.0.1")]
    public async Task RefreshAndRecreationPreserveRouteSelection(string addresses)
    {
        routes.Route.SourceIp = addresses;
        await service.EnsureCaddyAccessAsync(app, default);
        Assert.Equal(0, routes.Writes);
        app.PortMappingsJson = app.PortMappingsJson.Replace("50123", "51000");
        await service.EnsureCaddyAccessAsync(app, default);
        Assert.Equal(1, routes.Writes);
        Assert.Equal(addresses, routes.Route.SourceIp);
        Assert.Equal(8096, routes.Route.SourcePort);
        Assert.Equal("127.0.0.1", routes.Route.DestinationIp);
        Assert.Equal(51000, routes.Route.DestinationPort);
        await service.EnsureCaddyAccessAsync(app, default);
        Assert.Equal(1, routes.Writes);
    }

    [Fact]
    public async Task ExplicitReselectionOverridesEvenWhenRecipeAlreadyMatches()
    {
        await service.EnsureCaddyAccessAsync(app, default, Lan);
        Assert.Equal(Lan, routes.Route.SourceIp);
        Assert.Equal(1, routes.Writes);
        Assert.Equal(50123, routes.Route.DestinationPort);
        await service.EnsureCaddyAccessAsync(app, default, Lan);
        Assert.Equal(1, routes.Writes);
    }

    [Fact]
    public async Task DeletedRouteCannotReopenOnWildcardDuringRepair()
    {
        var previous = app.CaddyRouteId;
        app.ConfigurationJson = "{}";
        routes.Route.Id = null;
        await service.EnsureCaddyAccessAsync(app, default);
        Assert.Equal(0, routes.Writes);
        Assert.NotNull(previous);
        Assert.Equal(previous, app.CaddyRouteId);
    }

    [Fact]
    public async Task ChangedRouteKindDoesNotReceiveTheDockerTarget()
    {
        routes.Route.Kind = CaddyProxyRouteKind.HostnameReverseProxy;
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.EnsureCaddyAccessAsync(app, default));
        Assert.Equal(0, routes.Writes);
    }

    [Fact]
    public async Task NameAloneDoesNotGrantControlOfAnotherRoute()
    {
        app.CaddyRouteId = null;
        routes.Route.Name = "Home Lab: Jellyfin (00000000)";
        routes.Route.SourceIp = "0.0.0.0";
        routes.Route.DestinationPort = 9999;
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.EnsureCaddyAccessAsync(app, default));
        Assert.Null(app.CaddyRouteId);
        Assert.Equal(0, routes.Writes);
    }

    [Fact]
    public async Task VerifiedLegacyRouteKeepsItsBindingsAfterRelink()
    {
        app.CaddyRouteId = null;
        routes.Route.Name = "Home Lab: Jellyfin (00000000)";
        routes.Route.Description = "Home Lab browser access for Jellyfin. Managed by LMS.";
        await service.EnsureCaddyAccessAsync(app, default);
        Assert.Equal(routes.Route.Id, app.CaddyRouteId);
        Assert.Equal(Both, routes.Route.SourceIp);
        Assert.Equal(0, routes.Writes);
    }

    [Fact]
    public async Task ListenerUpdateRequiresAdministrationBeforeReadingRoutes()
    {
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => service.SetWebListenersAsync(
            app.Id, routes.Route.Id!.Value, new(Both,8096,true), ["127.0.0.1"]));
        Assert.Equal(0, routes.Writes);
    }

    [Theory]
    [InlineData("127.0.0.1")]
    [InlineData("127.0.0.1, 192.0.2.51, 100.64.12.1")]
    [InlineData("::1, 127.0.0.1")]
    [InlineData("192.0.2.51, 100.64.12.1")]
    public async Task OnlyChangeCaddySourceAddresses(string selection)
    {
        var editor = routes.Route;
        editor.ExpectedUpdatedAtUtc = DateTimeOffset.UtcNow;
        var result = await HomeLabService.SaveWebListenersAsync(routes, editor, editor.Id!.Value,
            new(Both,8096,true,editor.ExpectedUpdatedAtUtc), selection.Split(", "), default);
        Assert.Equal(selection, result.Address);
        Assert.Equal(selection, editor.SourceIp);
        Assert.Equal(8096, editor.SourcePort);
        Assert.Equal("127.0.0.1",editor.DestinationIp);
        Assert.Equal(50123,editor.DestinationPort);
        Assert.Equal(selection == Both ? 0 : 1, routes.Writes);
    }

    [Theory]
    [InlineData("")]
    [InlineData("0.0.0.0")]
    [InlineData("::")]
    [InlineData("127.0.0.1, 0.0.0.0")]
    [InlineData("not-an-ip")]
    public async Task EmptyOrWildcardCannotWidenAccess(string selection)
    {
        var editor = routes.Route;
        editor.ExpectedUpdatedAtUtc = DateTimeOffset.UtcNow;
        await Assert.ThrowsAsync<InvalidOperationException>(() => HomeLabService.SaveWebListenersAsync(routes, editor, editor.Id!.Value,
            new(Both,8096,true,editor.ExpectedUpdatedAtUtc), selection == "" ? [] : [selection], default));
        Assert.Equal(0, routes.Writes);
    }

    [Fact]
    public async Task RefuseStaleHomeLabEditorEvenWhenAddressesStillMatch()
    {
        var editor = routes.Route;
        editor.ExpectedUpdatedAtUtc = DateTimeOffset.UtcNow;
        await Assert.ThrowsAsync<InvalidOperationException>(() => HomeLabService.SaveWebListenersAsync(routes, editor, editor.Id!.Value,
            new(Both,8096,true,DateTimeOffset.UnixEpoch), ["127.0.0.1"], default));
        Assert.Equal(0, routes.Writes);
    }

    internal sealed class Admin : IHostAdministrationContext
    {
        public Task<Guid?> GetAdministratorIdAsync(CancellationToken token = default) => Task.FromResult<Guid?>(Guid.Empty);
    }

    [Fact]
    public async Task HomeLabChangeChecksSavedRouteAndOwnershipBeforeCallingCaddy()
    {
        using var connection = new SqliteConnection("Data Source=:memory:;Foreign Keys=False");
        await connection.OpenAsync();
        await using var db = new LinuxMadeSaneDbContext(new DbContextOptionsBuilder<LinuxMadeSaneDbContext>()
            .UseSqlite(connection).Options);
        await db.Database.EnsureCreatedAsync();
        app.Id = Guid.NewGuid();
        db.HomeLabInstallations.Add(app);
        await db.SaveChangesAsync();
        var host = new HomeLabService(db, null!, null!, null!, routes, null!, null!, administration: new Admin());
        var routeId = routes.Route.Id!.Value;
        routes.Route.ExpectedUpdatedAtUtc = DateTimeOffset.UtcNow;
        var original = new HomeLabWebListener(Both, 8096, true, routes.Route.ExpectedUpdatedAtUtc);
        await Assert.ThrowsAsync<InvalidOperationException>(() => host.SetWebListenersAsync(app.Id, Guid.NewGuid(), original, ["127.0.0.1"]));
        var loopback = await host.SetWebListenersAsync(app.Id, routeId, original, ["127.0.0.1"]);
        Assert.Equal("127.0.0.1", loopback.Address);
        Assert.Equal(50123, routes.Route.DestinationPort);
        app.ConfigurationJson = """{"lms-management-owner":"external"}""";
        await db.SaveChangesAsync();
        await Assert.ThrowsAsync<InvalidOperationException>(() => host.SetWebListenersAsync(app.Id, routeId, loopback, [Lan]));
        Assert.Equal(1, routes.Writes);
    }

    internal sealed class Routes : ICaddyIntegrationService
    {
        public CaddyProxyRouteEditor Route { get; } = new()
        {
            Id = Guid.NewGuid(), Kind = CaddyProxyRouteKind.PortForward,
            SourceIp = Both, SourcePort = 8096, DestinationIp = "127.0.0.1", DestinationPort = 50123
        };
        public int Writes { get; private set; }
        public Task<CaddyProxyRouteEditor> GetEditorAsync(Guid? id, CancellationToken token) => Task.FromResult(Route);
        public Task<Guid> SaveRouteAsync(CaddyProxyRouteEditor editor, CancellationToken token)
        {
            Writes++;
            return Task.FromResult(editor.Id!.Value);
        }
        public Task<CaddyIntegrationDashboardViewModel> GetDashboardAsync(CancellationToken token) =>
            Task.FromResult(new CaddyIntegrationDashboardViewModel(true, "", true, true, true, true, "", "", "",
                [new(Route.Id!.Value, Route.Kind, "", Route.Name, "", "", Route.Description, false, "", "", "", [], default)], []));
        public Task DeleteRouteAsync(Guid routeId, CancellationToken token) => throw new NotSupportedException();
        public Task<CaddyOperationResultViewModel> CheckRouteAsync(Guid routeId, CancellationToken token) => throw new NotSupportedException();
        public Task<CaddyOperationResultViewModel> InstallAsync(CancellationToken token) => throw new NotSupportedException();
        public Task<CaddyOperationResultViewModel> ReloadAsync(CancellationToken token) => throw new NotSupportedException();
        public Task<CaddyOperationResultViewModel> RestartAsync(CancellationToken token) => throw new NotSupportedException();
    }
}
