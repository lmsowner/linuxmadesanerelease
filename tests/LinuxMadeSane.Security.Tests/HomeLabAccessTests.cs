// Copyright (c) 2026 LMS Developer. See LICENSE.md.
using System.Net;
using LinuxMadeSane.Application.Contracts.EdgeGateway;
using LinuxMadeSane.Core.Enums;
using LinuxMadeSane.Core.Models.HomeLab;
using LinuxMadeSane.Web.Services;

public class HomeLabAccessTests
{
    private static readonly HomeLabRecipeListenInterface[] Interfaces =
        [new("lan", "192.168.1.5"), new("tailscale0", "100.64.0.3", IsTailnet: true), new("lo", "127.0.0.1")];

    [Fact]
    public void ExplicitRouteUsesOnlyItsOwnAddressAndPort()
    {
        var route = new HomeLabWebListener("192.168.1.5", 9010, true);
        var result = Assert.Single(HomeLabAccess.Describe(route, "http://other:88/web?q=1", Interfaces,
            [new(IPAddress.Parse("192.168.1.5"), 9010)]));
        Assert.True(result.Listening);
        Assert.Equal("http://192.168.1.5:9010/web?q=1", result.Url);
        var stopped = Assert.Single(HomeLabAccess.Describe(route, "/web", Interfaces,
            [new(IPAddress.Parse("100.64.0.3"), 9010), new(IPAddress.Any, 8010)]));
        Assert.False(stopped.Listening);
        Assert.Null(stopped.Url);
    }

    [Theory]
    [InlineData("192.168.1.5, 100.64.0.3", 2)]
    [InlineData("0.0.0.0", 3)]
    public void ListsEachAddressAndNeverLinksToLoopback(string ip, int count)
    {
        var rows = HomeLabAccess.Describe(new(ip, 8123, true), "/", Interfaces, [new(IPAddress.Any, 8123)]).ToArray();
        Assert.Equal(count, rows.Length);
        Assert.All(rows, r => Assert.True(r.Listening));
        Assert.Equal(2, rows.Count(r => r.Url != null));
        Assert.Contains(rows, r => r.Network == "Tailscale" && r.Url == "http://100.64.0.3:8123/");
    }

    [Fact]
    public void MissingInventoryDoesNotConfirmListening()
    {
        var row = Assert.Single(HomeLabAccess.Describe(new("fd12::5", 9001, false), "/media", Interfaces));
        Assert.Null(row.Listening);
        Assert.Equal("http://[fd12::5]:9001/media", row.Url);
        Assert.Empty(HomeLabAccess.Describe(new("invalid", 9001, true), "/", Interfaces));
    }

    [Fact]
    public void RemoteOpenRequiresALiveMatchingPublicHttpsRoute()
    {
        var id = Guid.NewGuid();
        var route = new EdgeGatewayRouteListItem(id, true, "Reader", "reader.example.org", "example.org",
            "/", false, false, "http://127.0.0.1:9000", default, false, false, false, "", "", false,
            null, null, default, "", default);
        var endpoint = new HomeLabServiceEndpoint(Guid.NewGuid(), Guid.NewGuid(), "reader", "web",
            HomeLabEndpointScope.Public, "https://reader.example.org", "https", route.Hostname, 443,
            "/", null, id, default, "", null, default, default);
        Assert.Equal("https://reader.example.org/web", HomeLabAccess.PublishedUrl([endpoint], [route], "http://host:9000/web"));
        Assert.Null(HomeLabAccess.PublishedUrl([endpoint], [], "/web"));
        Assert.Null(HomeLabAccess.PublishedUrl([endpoint], [route with { Enabled = false }], "/web"));
        Assert.Null(HomeLabAccess.PublishedUrl([endpoint], [route with { Id = Guid.NewGuid() }], "/web"));
        Assert.Null(HomeLabAccess.PublishedUrl([endpoint with { Scope = HomeLabEndpointScope.Lan }], [route], "/web"));
        foreach (var invalid in new[] { "http://reader.example.org", "https://other.example.org", "https://reader.example.org:9000", "http://host:9000" })
            Assert.Null(HomeLabAccess.PublishedUrl([endpoint with { Url = invalid }], [route], "/web"));
    }
}
