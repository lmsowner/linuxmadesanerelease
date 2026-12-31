// Copyright (c) 2026 LMS Developer. See LICENSE.md.
using System.Net;
using System.Security.Claims;
using LinuxMadeSane.Application.Contracts.EdgeGateway;
using LinuxMadeSane.Application.Interfaces;
using LinuxMadeSane.Application.Services.EdgeGateway;
using LinuxMadeSane.Core.Enums;
using LinuxMadeSane.Core.Abstractions;
using LinuxMadeSane.Core.Models.RdpOptimizer;
using LinuxMadeSane.Infrastructure.Persistence;
using LinuxMadeSane.Infrastructure.Stores;
using LinuxMadeSane.Web.Services.Virtualisation;
using Microsoft.EntityFrameworkCore;

namespace LinuxMadeSane.Tests;

public sealed class EdgeGuestRouteTests
{
    private sealed class Lease(Guid guest) : IEdgeGatewayGuestLease
    {
        public bool Current = true;
        public int Checks;
        public Task<bool> MatchesAsync(Guid id, string address, CancellationToken token)
        {
            Checks++;
            return Task.FromResult(Current && id == guest && address == "192.168.122.8");
        }
    }

    [Fact]
    public async Task PersistedRouteChecksGuestAfterMfaAndKeepsItsIdentityAcrossEdits()
    {
        var guest = Guid.NewGuid();
        var lease = new Lease(guest);
        var draft = new GuestServiceDraft(guest, "Test", "192.168.122.8", Guid.NewGuid());
        var editor = new EdgeGatewayRouteEditor { DomainName = "lab.test", Hostname = "app" };
        draft.Prepare(editor);
        editor.Enabled = true;
        draft.Validate(editor);
        await using var db = new LinuxMadeSaneDbContext(new DbContextOptionsBuilder<LinuxMadeSaneDbContext>()
            .UseSqlite("Data Source=:memory:").Options);
        await db.Database.OpenConnectionAsync();
        await db.Database.EnsureCreatedAsync();
        var store = new SqliteEdgeGatewayStore(db);
        var generator = new EdgeGatewayCaddyfileGenerator(new());
        var service = new EdgeGatewayService(store, null!, null!, generator, null!, null!, null!, null!, null!,
            null!, null!, null!, null!, new(), guestLease: lease);
        lease.Current = false;
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.SaveRouteAsync(editor));
        Assert.Empty(await store.ListRoutesAsync());
        lease.Current = true;
        var routeId = await service.SaveRouteAsync(editor);
        db.ChangeTracker.Clear();
        editor = await service.GetEditorAsync(routeId);
        Assert.Equal(guest, editor.VirtualMachineId);
        editor.VirtualMachineId = null;
        editor.Notes = "";
        await service.SaveRouteAsync(editor);
        var route = Assert.Single(await store.ListRoutesAsync());
        Assert.Equal(guest, route.VirtualMachineId);
        Assert.Empty(route.Notes);
        var config = generator.Generate([route]);
        Assert.Contains("forward_auth ", config);
        Assert.Contains($"header_up X-LMS-Guest-Route {EdgeGatewayCaddyfileGenerator.GuestRouteKey(route)}", config);
        Assert.DoesNotContain("X-LMS-Guest-Route", generator.Generate([route with { VirtualMachineId = null }]));
        Assert.Contains("header_up Cookie \"(?i)", config);
        Assert.Contains("header_up -X-LMS-*", config);
        Assert.Throws<InvalidOperationException>(() => generator.Generate([route with { TargetPort = 22 }]));
        Assert.Throws<InvalidOperationException>(() => generator.Generate([route with { SkipUpstreamTlsVerification = true }]));
        Assert.Throws<InvalidOperationException>(() => generator.Generate([route with { AuthMode = EdgeGatewayAuthMode.PassThrough }]));
        editor.TargetHost = "192.168.122.9";
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.SaveRouteAsync(editor));

        var context = new EdgeGatewayAuthCheckContext(route.Hostname, "https", "/", "198.51.100.1",
            route.Hostname, IPAddress.Loopback, new ClaimsPrincipal(new ClaimsIdentity(
                [new Claim(ClaimTypes.Email, "user@lab.test"), new Claim("amr", "mfa")], "fixture")),
            GuestRoute: EdgeGatewayCaddyfileGenerator.GuestRouteKey(route));
        lease.Checks = 0;
        Assert.Equal(403, (await service.EvaluateAuthAsync(context with { GuestRoute = null })).StatusCode);
        Assert.Equal(403, (await service.EvaluateAuthAsync(context with
            { GuestRoute = EdgeGatewayCaddyfileGenerator.GuestRouteKey(route with { TargetPort = 8443 }) })).StatusCode);
        Assert.Equal(0, lease.Checks);
        Assert.Equal(200, (await service.EvaluateAuthAsync(context)).StatusCode);
        lease.Current = false;
        Assert.Equal(403, (await service.EvaluateAuthAsync(context)).StatusCode);
        Assert.Equal(2, lease.Checks);
        await service.DeleteRouteAsync(routeId);
        Assert.Empty(await store.ListRoutesAsync());
    }

    private sealed class DelayedHost(Guid guest) : ILinuxCommandRunner
    {
        public readonly TaskCompletionSource Ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Reads;
        public string Address = "192.168.122.8";
        public async Task<LinuxCommandResult> RunAsync(LinuxCommandRequest request, bool dryRun,
            CancellationToken cancellationToken = default)
        {
            Reads++;
            await Ready.Task.WaitAsync(cancellationToken);
            var output = request.Arguments.Contains("dumpxml")
                ? $"""
                  <domain><uuid>{guest}</uuid><metadata><managed xmlns="urn:linuxmadesane:virtualisation:1"/></metadata>
                  <devices><interface type="network"><mac address="52:54:00:ab:cd:ef"/></interface></devices></domain>
                  """
                : $"vnet0 52:54:00:ab:cd:ef ipv4 {Address}/24";
            return new LinuxCommandResult("virsh", 0, output, "", DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, false);
        }
    }

    [Fact]
    public async Task SimultaneousRequestsShareTheRunningReadOnly()
    {
        var guest = Guid.NewGuid();
        var host = new DelayedHost(guest);
        var verifier = new EdgeGatewayGuestLease(host);
        using var stop = new CancellationTokenSource();
        var first = verifier.MatchesAsync(guest, host.Address, stop.Token);
        var burst = Enumerable.Range(0, 30).Select(_ => verifier.MatchesAsync(guest, host.Address, default)).ToArray();
        var wrong = verifier.MatchesAsync(guest, "192.168.122.7", default);
        Assert.Equal(1, host.Reads);
        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
        host.Ready.SetResult();
        Assert.All(await Task.WhenAll(burst), Assert.True);
        Assert.False(await wrong);
        Assert.Equal(2, host.Reads);
        host.Address = "192.168.122.7";
        Assert.False(await verifier.MatchesAsync(guest, "192.168.122.8", default));
        Assert.Equal(4, host.Reads);
    }
}
