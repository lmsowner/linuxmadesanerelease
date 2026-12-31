// Copyright (c) 2026 LMS Developer. See LICENSE.md.
using LinuxMadeSane.Web.Services.Virtualisation;
using Microsoft.Extensions.DependencyInjection;

namespace LinuxMadeSane.Tests.Security;

public sealed partial class VirtualProvisionTests
{
    [Fact]
    public async Task SimpleSearchesNeverNeedTheProviderEvenWhenTheGuideIsOffline()
    {
        var ai = new Advisor { Result = "Must not be called" };
        await using var services = Providers(ai);
        var discovery = new OsDiscovery(ai, services.GetRequiredService<IServiceScopeFactory>());
        var provider = (await discovery.AvailableAsync(default))!;
        foreach (var preset in OsPrompt.Presets)
        {
            var found = await discovery.AskAsync(Host, provider, preset.Text, default);
            Assert.False(found.DirectoryAvailable);
            if (preset.Id == "overview")
            {
                Assert.Equal(10, found.Items.Length);
                Assert.All(found.Items, c =>
                {
                    Assert.True(c.Image != null || OsEditions.Indexes(c.Name, Host.Architecture).Any());
                    Assert.NotNull(c.Suggested);
                    Assert.Equal("https", c.Source!.Scheme);
                });
            }
        }
        Assert.False((await discovery.AskAsync(Host, provider, OsDiscovery.DefaultQuestion, default)).Cached);
        var gaming = await discovery.AskAsync(Host, provider, "find me a gaming distro", default);
        Assert.Contains(gaming.Items, item => item.Name == "SteamOS");
        Assert.DoesNotContain(gaming.Items, item => item.Group == "Desktop");
        var mint = await discovery.AskAsync(Host, provider, "Mint Xfce", default);
        Assert.Contains("Xfce", Assert.Single(mint.Items).Name);
        Assert.Equal(0, ai.Searches);
        Assert.Null(ai.Request);
        ai.Actor = null;
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => discovery.AskAsync(Host, provider, OsDiscovery.DefaultQuestion, default));
    }

    [Theory]
    [InlineData("top 10 linux distos", "overview")]
    [InlineData("Show me the top ten Linux distributions", "overview")]
    [InlineData("linux for beginners", "beginner")]
    [InlineData("Linux Mint", "project")]
    [InlineData("Alpine", "project")]
    [InlineData("low memory server", "small-server")]
    [InlineData("gaming linux distro", "gaming")]
    [InlineData("Compare gaming distros for a VM with 8 GiB RAM", null)]
    [InlineData("Compare Linux desktops for video editing", null)]
    public void LookupOrResearch(string text, string? expected) =>
        Assert.Equal(expected, DistroSearch.Match(text)?.Topic);

    [Fact]
    public void DirectoryUsesKnownMetadataOnlyAndKeepsLocalVersions()
    {
        const string data = """
            {"props":{"distros":[
              {"slug":"unknown","difficulty_level":"advanced"},
              {"slug":"debian","name":"BAD","difficulty_level":"intermediate","hardware_requirements_low":true,
               "description":"BAD","use_cases":["server","BAD"],"url":"https://wrong.example/"},
              {"slug":"debian","difficulty_level":"advanced"},
              {"slug":"linux-mint","difficulty_level":"beginner","release_model":"lts"},
              {"slug":"fedora","difficulty_level":"BAD"}
            ]}}
            """;
        var guide = LinuxGuide.Parse($"<div data-page=\"{System.Net.WebUtility.HtmlEncode(data)}\">");
        Assert.Equal(["debian", "linux-mint"], guide.Select(e => e.Slug));
        Assert.Equal(["server"], guide[0].Uses);
        Assert.True(guide[0].Light);
        var first = new DistroSearch("overview").Rank(Host, guide).First();
        Assert.Equal("Debian 13", first.Name);
        Assert.Equal("Intermediate", first.Level);
        Assert.Equal("www.debian.org", first.Source!.Host);
        Assert.Equal("linuxbasecamp.com", new Uri(first.GuideUrl!).Host);
        Assert.NotNull(first.Image);
        var offline = new DistroSearch("overview").Rank(Host, []);
        var labelled = DistroSearch.AddLevels(offline, guide);
        Assert.Equal(offline.Select(c => c.Id), labelled.Select(c => c.Id));
        Assert.Equal(offline.Select(c => c.Image), labelled.Select(c => c.Image));
        Assert.Equal("Intermediate", labelled.Single(c => c.Name == "Debian 13").Level);
        var mint = Assert.Single(new DistroSearch("beginner").Rank(Host, guide));
        Assert.StartsWith("Linux Mint", mint.Name);
        Assert.Empty(new DistroSearch("beginner").Rank(Host with { Architecture = "mips" }, guide));
        Assert.Empty(LinuxGuide.Parse("<div data-page=\"{oops}\">"));
    }
}
