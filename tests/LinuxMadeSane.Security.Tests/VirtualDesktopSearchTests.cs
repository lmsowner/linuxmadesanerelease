// Copyright (c) 2026 LMS Developer. See LICENSE.md.
using LinuxMadeSane.Web.Services.Virtualisation;
using Microsoft.Extensions.DependencyInjection;

namespace LinuxMadeSane.Tests.Security;

public sealed partial class VirtualProvisionTests
{
    [Theory]
    [InlineData("Linux desktops using xfce", "Xfce")]
    [InlineData("XFCE4", "Xfce")]
    [InlineData("distros with Cinnamon", "Cinnamon")]
    [InlineData("Linux desktops using KDE Plasma", "KDE")]
    [InlineData("GNOME desktop", "GNOME")]
    [InlineData("Linux Mint Xfce", "Xfce")]
    [InlineData("Debian with Xfce", "Xfce")]
    public void DesktopLookupUsesTheDirectory(string query, string expected)
    {
        var search = Assert.IsType<DistroSearch>(DistroSearch.Match(query));
        Assert.Equal("environment", search.Topic);
        Assert.Equal(expected, search.Edition);
        Assert.Null(DistroSearch.Match("Compare Linux desktops using Xfce for a 2 GiB VM"));
        Assert.Null(DistroSearch.Match("Linux desktops without Xfce"));
    }

    [Fact]
    public async Task DesktopMatchesKeepInstallableEntriesAndIncludeAllKnownDirectoryOptions()
    {
        const string question = "Linux desktops using xfce";
        var ai = new Advisor();
        await using var services = Providers(ai);
        var discovery = new OsDiscovery(ai, services.GetRequiredService<IServiceScopeFactory>());
        var provider = (await discovery.AvailableAsync(default))!;
        var initial = (await discovery.AskAsync(Host, provider, question, default)).Items;
        Assert.Null(ai.Request);
        Assert.Equal(0, ai.Searches);
        Assert.Contains(initial, item => item.Name == "Xubuntu");
        Assert.Contains(initial, item => item.Name == "Debian");
        Assert.EndsWith("Xfce", Assert.Single(initial.Where(item => item.Image != null)).Name);
        string[] slugs = ["manjaro", "fedora", "linux-mint", "debian", "xubuntu", "mx-linux", "arch-linux",
            "zorin-os-lite", "kali-linux", "mageia", "solus", "nixos", "gentoo", "void-linux", "unknown"];
        var json = System.Text.Json.JsonSerializer.Serialize(new { props = new { distros = slugs.Select(slug => new
        {
            slug, difficulty_level = "beginner", desktop_environments = new[] { "xfce", "gnome", "https://wrong.example" }
        }) } });
        var labels = LinuxGuide.Parse($"<div data-page=\"{System.Net.WebUtility.HtmlEncode(json)}\">");
        Assert.All(labels, row => Assert.Equal(["Xfce", "GNOME"], row.Desktops));
        var matches = DistroSearch.Match(question)!.Rank(Host, labels);
        Assert.Equal(slugs.Length - 1, matches.Length);
        Assert.Equal(initial.Select(i => i.Id), matches.Take(initial.Length).Select(i => i.Id));
        Assert.Equal(matches.Length, matches.DistinctBy(i => i.Id).Count());
        Assert.All(matches, match =>
        {
            Assert.Equal("Xfce", match.Desktop);
            Assert.Equal("Beginner", match.Level);
            Assert.DoesNotContain("wrong.example", match.Website);
            Assert.DoesNotContain("Server", match.Name);
        });
    }

    [Fact]
    public void VersionDropdownFiltersOtherDesktopsAndPreservesTheSelectedRelease()
    {
        var mint = OsEditions.LocalChoices(Host, "Mint", []);
        var exact = Assert.Single(InstallVersion.List(mint, mint, [], "Xfce"));
        Assert.True(exact.Saved);
        Assert.EndsWith("Xfce", exact.Label);
        var debian = OsEditions.LocalChoices(Host, "Debian", []);
        var live = OsEditions.Indexes("Debian", "x86_64").Last();
        var isos = OsEditions.Parse(live, $"{Digest} *debian-live-13.8.0-amd64-xfce.iso\n{new string('b',64)} *debian-live-13.8.0-amd64-kde.iso");
        Assert.EndsWith("Xfce", Assert.Single(InstallVersion.List(debian, [], isos.ToArray(), "Xfce")).Label);

        var files = new[] { "26.04.5-minimal", "26.04.10-desktop", "26.10-minimal", "26.10-desktop" };
        var manifest = string.Join("\n", files.Select((file,i) => $"{new string((char)('a'+i),64)} *xubuntu-{file}-amd64.iso"));
        var editions = OsEditions.Indexes("Xubuntu", "x86_64").SelectMany(i => OsEditions.Parse(i, manifest)).ToArray();
        var versions = InstallVersion.List([], [], editions, "Xfce");
        Assert.Equal(4, versions.Length);
        Assert.Equal("Xubuntu 26.10 · Desktop", versions.First().Label);
        Assert.Equal("Xubuntu 26.04.10 · Desktop", versions[2].Label);
        var selected = InstallVersion.Preferred(versions, "Xubuntu 26.04.5 Minimal")!;
        Assert.Contains("fewer apps", selected.Summary);
        Assert.Same(selected, versions.Single(v => v.Id == selected.Id));
        Assert.Null(InstallVersion.Preferred(versions, "Xubuntu 25.10 Desktop"));
        Assert.Empty(InstallVersion.List([], [], editions, "GNOME"));
    }

    [Fact]
    public async Task UnverifiedNamesHaveNoInstallerOrLinksAndDuplicatesAreReconciled()
    {
        var ai = new Advisor { Result = """
            {"results":[
            {"name":"Debian","source":"https://alpinelinux.org/downloads/"},
            {"name":"Debian","source":"https://debian.org/"},
            {"name":"Windows 11","source":"https://wrong.example/"},
            {"name":"Alpine","source":"https://wrong.example/"},
            {"name":"Alpine","source":"https://alpinelinux.org/downloads/","benefit":"Small","tradeoff":"Few tools","requirements":"VM"}]}
            """ };
        await using var services = Providers(ai);
        var discovery = new OsDiscovery(ai, services.GetRequiredService<IServiceScopeFactory>());
        var provider = (await discovery.AvailableAsync(default))!;
        var result = await discovery.AskAsync(Host, provider, "Compare desktops for 2 GiB RAM", default);
        Assert.Equal("Alpine", Assert.Single(result.Items).Name);
        Assert.Equal(["Debian"], result.Unconfirmed);
    }
}
