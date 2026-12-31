// Copyright (c) 2026 LMS Developer. See LICENSE.md.
using System.Net;
using LinuxMadeSane.Core.Enums;
using LinuxMadeSane.Core.Models.Caddy;
using LinuxMadeSane.Application.Services;
using Store = LinuxMadeSane.Infrastructure.Services.SqliteCaddyIntegrationDataService;

namespace LinuxMadeSane.Tests;

public class CaddySaveTests
{
    private const string Lan = "192.0.2.10";
    private const string Vpn = "100.64.1.5";
    private static readonly HashSet<IPAddress> Active = [IPAddress.Parse(Lan), IPAddress.Parse(Vpn)];

    [Theory]
    [InlineData("0.0.0.0, 100.64.1.5")]
    [InlineData("127.0.0.1; *")]
    [InlineData("[::] 192.0.2.10")]
    [InlineData("::ffff:0.0.0.0\n192.0.2.10")]
    [InlineData("192.0.2.10,invalid")]
    public void AmbiguousSelectionIsRejectedBeforeRendering(string addresses) =>
        Assert.Throws<InvalidOperationException>(() => CaddyIntegrationService.NormalizeSourceSelection(addresses));

    [Fact]
    public void ExplicitAddressesStaySeparate()
    {
        Assert.Equal($"{Lan}, {Vpn}", CaddyIntegrationService.NormalizeSourceSelection($"{Lan}, {Vpn}, {Lan}"));
        Assert.Equal("0.0.0.0", CaddyIntegrationService.NormalizeSourceSelection("*"));
        Assert.Equal("127.0.0.1", CaddyIntegrationService.NormalizeSourceSelection(""));
        Store.ValidateNewListeners([Lan, Vpn], [Lan], 8080, Active,
            [new(IPAddress.Parse(Lan), 8080), new(IPAddress.Parse(Vpn), 8000), new(IPAddress.Loopback, 8080)]);
        Store.ValidateNewListeners([Lan], ["0.0.0.0"], 8080, Active, [new(IPAddress.IPv6Any, 8080)]);
    }

    [Theory]
    [InlineData(Vpn)]
    [InlineData("0.0.0.0")]
    [InlineData("::")]
    public void OccupiedAdditionalAddressIsRejected(string taken) =>
        Assert.Throws<InvalidOperationException>(() => Store.ValidateNewListeners([Lan, Vpn], [Lan], 8080, Active,
            [new(IPAddress.Parse(taken), 8080)]));

    [Fact]
    public void MissingTunnelCannotBeAdded() =>
        Assert.Throws<InvalidOperationException>(() => Store.ValidateNewListeners([Lan, Vpn], [Lan], 8080,
            [IPAddress.Parse(Lan)], []));

    [Theory]
    [InlineData("0.0.0.0", "192.0.2.10, 100.64.1.5", true)]
    [InlineData("127.0.0.1, 192.0.2.10", "192.0.2.10", true)]
    [InlineData("127.0.0.1", "127.0.0.2", true)]
    [InlineData("0.0.0.0", "127.0.0.1, 100.64.1.5", false)]
    [InlineData("192.0.2.10", "192.0.2.10, 100.64.1.5", false)]
    public void GatewayDependsOnExactLoopbackPortAndRouteKind(string old, string requested, bool breaks)
    {
        var saved = new CaddyProxyRouteDefinition(Guid.NewGuid(), "Media", "", "", "", false, default, default,
            CaddyProxyRouteKind.PortForward, old, 8080);
        Assert.Equal(breaks, Store.RemovesGatewayListener(saved, saved with { SourceIp = requested }));
        Assert.True(Store.RemovesGatewayListener(saved, saved with { SourcePort = 8081 }));
        Assert.True(Store.RemovesGatewayListener(saved, saved with { Kind = CaddyProxyRouteKind.HostnameReverseProxy }));
    }

    [Fact]
    public void ListenerCheckUsesOnlyTheExactLocalSocket()
    {
        var actual = Store.ListeningAddresses("""
            LISTEN 0 1024 192.0.2.10:8080 0.0.0.0:*
            LISTEN 0 1024 100.64.1.5:80801 0.0.0.0:*
            LISTEN 0 1024 *:8080 *:*
            LISTEN 0 1024 [fd12::1]:8080 [::]:*
            LISTEN 0 1024 127.0.0.1:8088 100.64.1.5:8080
            """, 8080);
        Assert.True(actual.SetEquals([Lan, "0.0.0.0", "fd12::1"]));
        Assert.DoesNotContain(Vpn, actual);
    }
}
