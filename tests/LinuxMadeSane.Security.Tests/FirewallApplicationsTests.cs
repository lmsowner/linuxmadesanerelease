// Copyright (c) 2026 LMS Developer. See LICENSE.md.
using System.Net;
using LinuxMadeSane.Infrastructure.Persistence;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using LinuxMadeSane.Application.Interfaces;
using LinuxMadeSane.Infrastructure.Services;

namespace LinuxMadeSane.Tests;

public class FirewallApplicationsTests
{
    private static readonly FirewallApplications Apps = new(
        [new("Broken", "bad", "incorrect", 9005),
         new("Dual", "dual", "192.0.2.40, 100.64.1.2", 9004),
         new("Media", "media-1", "192.0.2.40", 8096), new("Gallery", "photos", null, null)],
        [
            new("media-1", true, "", "") { Bindings = [new(50331,8096,"tcp","127.0.0.1")] },
            new("photos", true, "", "") { Bindings = [new(9001,80,"tcp","100.64.1.2")] },
            new("backup", true, "", "") { Bindings = [new(9002,80,"udp","0.0.0.0"), new(9003,80,"tcp","::")] },
            new("old", false, "", "") { Bindings = [new(9999,80,"tcp","0.0.0.0")] }
        ],
        [("ens160",IPAddress.Parse("192.0.2.40")), ("tailscale0",IPAddress.Parse("100.64.1.2")),
         ("ens160",IPAddress.Parse("2001:db8::10"))]);

    [Fact]
    public async Task CaddyRoutesStillShowWhenDockerUnavailable()
    {
        using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var services = new ServiceCollection()
            .AddDbContext<LinuxMadeSaneDbContext>(o => o.UseSqlite(connection)).BuildServiceProvider();
        using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            CREATE TABLE home_lab_installations(DisplayName TEXT, ContainerName TEXT, CaddyRouteId TEXT);
            CREATE TABLE caddy_proxy_routes(Id TEXT, SourceIp TEXT, SourcePort INTEGER);
            INSERT INTO home_lab_installations VALUES ('Reader','reader','A'),('Other','other',NULL);
            INSERT INTO caddy_proxy_routes VALUES ('A','192.0.2.40,100.64.1.2',8500);
            """;
        await cmd.ExecuteNonQueryAsync();
        var apps = await FirewallApplications.ReadAsync(services.GetRequiredService<IServiceScopeFactory>(), default);
        Assert.Equal("Home Lab · Reader via Caddy", apps.Listener(new("tcp",8500,"100.64.1.2")));
    }

    [Theory]
    [InlineData("[1] 8096/tcp ALLOW IN Anywhere","Media via Caddy")]
    [InlineData("[2] 8096 ALLOW IN Anywhere","Media via Caddy")]
    [InlineData("[3] 8096/udp ALLOW IN Anywhere","")]
    [InlineData("[4] 8096/tcp (v6) ALLOW IN Anywhere (v6)","")]
    [InlineData("[5] 8096/tcp on tailscale0 ALLOW IN Anywhere","")]
    [InlineData("[6] 100.64.1.2 8096/tcp DENY IN Anywhere","")]
    [InlineData("[7] 192.0.2.0/24 8096/tcp DENY IN Anywhere","Media")]
    [InlineData("[8] 9000:9010/udp ALLOW IN Anywhere","Docker · backup")]
    [InlineData("[9] 9003/tcp (v6) LIMIT IN Anywhere (v6)","Docker · backup")]
    [InlineData("[10] 9003/tcp ALLOW IN Anywhere","")]
    [InlineData("[11] 50331/tcp ALLOW IN Anywhere","")]
    [InlineData("[12] 80/tcp ALLOW IN Anywhere","")]
    [InlineData("[13] 9999/tcp ALLOW IN Anywhere","")]
    [InlineData("[14] 9001/tcp ALLOW OUT Anywhere","")]
    [InlineData("[15] 9001/tcp ALLOW FWD Anywhere","")]
    [InlineData("ufw allow 9001/tcp comment 'app'","Gallery (photos)")]
    [InlineData("ufw allow in on ens160 proto tcp from any to 192.0.2.40 port 8096","Media")]
    [InlineData("ufw allow 9005/tcp","")]
    [InlineData("[16] 9004/tcp on ens160 ALLOW IN Anywhere","Dual")]
    [InlineData("[17] 9004/tcp on tailscale0 ALLOW IN Anywhere","Dual")]
    [InlineData("ufw deny 9002/udp","Docker · backup")]
    [InlineData("ufw allow out 9001/tcp","")]
    public void MatchesOnlyRelatedEndpoints(string input, string expected)
    {
        var rules = input.StartsWith("ufw ") ? LocalUfwFirewallService.ParseAddedRules(input)
                                              : LocalUfwFirewallService.ParseNumberedRules(input);
        var label = Apps.Rule(Assert.Single(rules));
        if (expected == "") Assert.Empty(label);
        else Assert.Contains(expected,label);
    }

    [Fact]
    public void ListenerMatchesThePublishedPort()
    {
        Assert.Contains("Media via Caddy",Apps.Listener(new("tcp",8096,"192.0.2.40")));
        Assert.Empty(Apps.Listener(new("tcp",8096,"100.64.1.2")));
        Assert.Contains("Gallery",Apps.Listener(new("tcp",9001,"100.64.1.2")));
        Assert.Contains("backup",Apps.Listener(new("udp",9002,"any")));
        Assert.Empty(Apps.Listener(new("tcp",9002,"any")));
    }
}
