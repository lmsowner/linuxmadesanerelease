// Copyright (c) 2026 LMS Developer. See LICENSE.md.
using LinuxMadeSane.Web.Services.Virtualisation;
using Microsoft.Extensions.DependencyInjection;

namespace LinuxMadeSane.Tests.Security;

public sealed partial class VirtualProvisionTests
{
    [Fact]
    public void VersionChooserOffersExplicitEditionsAndKeepsUnrelatedProjectsSeparate()
    {
        var mint = OsEditions.LocalChoices(Host, "Mint 27 Cinnamon Edition", []);
        Assert.Equal(3, mint.Length);
        Assert.All(mint, image => Assert.StartsWith("Linux Mint", image.Name));
        var mate = mint.Single(image => image.Name.EndsWith("MATE"));
        Assert.Equal(mate, OsEditions.LocalChoices(Host, mate.Name, [mate]).First());
        Assert.Single(OsEditions.LocalChoices(Host, mate.Name, [mate]), i => i.Id == mate.Id);
        Assert.Empty(OsEditions.LocalChoices(Host with { Architecture = "aarch64" }, mate.Name, [mate]));
        Assert.Empty(OsEditions.LocalChoices(Host, "Kubuntu 26.04", []));
        Assert.Empty(OsEditions.LocalChoices(Host, "SteamOS", []));
        Assert.Empty(OsEditions.LocalChoices(Host, "Linux Minty", []));
        Assert.Empty(OsEditions.LocalChoices(Host, "openSUSE Tumbleweed", []));
        Assert.Contains(OsEditions.LocalChoices(Host, "Ubuntu 26.04 Server", []),
            i => i.Name == "Ubuntu Server 26.04 LTS");
        Assert.Single(OsEditions.LocalChoices(Host, "Home Assistant OS", []));
    }

    [Theory]
    [InlineData("Kubuntu 26.04 LTS", "x86_64", "kubuntu-26.04.1-desktop-amd64.iso", "Kubuntu 26.04.1 · Desktop")]
    [InlineData("Xubuntu 26.10 Desktop", "x86_64", "xubuntu-26.10-desktop-amd64.iso", "Xubuntu 26.10 · Desktop")]
    [InlineData("Xubuntu", "x86_64", "xubuntu-26.04-minimal-amd64.iso", "Xubuntu 26.04 · Minimal")]
    [InlineData("Debian", "aarch64", "debian-13.8.0-arm64-netinst.iso", "Debian 13.8.0 · Network installer")]
    [InlineData("Debian 13", "x86_64", "debian-live-13.8.0-amd64-kde.iso", "Debian 13.8.0 · KDE")]
    [InlineData("Rocky Linux", "x86_64", "Rocky-10.3-x86_64-minimal.iso", "Rocky Linux 10.3 · Minimal")]
    [InlineData("AlmaLinux", "aarch64", "AlmaLinux-10.3-aarch64-boot.iso", "AlmaLinux 10.3 · Network installer")]
    public async Task PublishedInstallerUsesReviewedDigestAndFixedOrigin(string name, string arch, string file, string title)
    {
        var indexes = OsEditions.Indexes(name, arch).ToArray();
        var line = indexes.First().Manifest.AbsolutePath.EndsWith("CHECKSUM")
            ? $"SHA256 ({file}) = {Digest}" : $"{Digest} *{file}";
        var entry = Assert.Single(indexes.SelectMany(i => OsEditions.Parse(i, line)));
        Assert.Equal(title, entry.DisplayName);
        Assert.Equal(Digest, entry.Link.Sha256);
        Assert.Contains(indexes, i => new Uri(i.Manifest, file).AbsoluteUri == entry.Link.Url);
        var host = Host with { Architecture = arch };
        var approved = Assert.IsType<MediaLink>(await Provisioner.PrepareLinkAsync(host, entry.Link, default));
        Assert.True(approved.FromPicker);
        Assert.Contains(file, Provisioner.ReviewLink(host, approved).Item2);
        Assert.Equal(Digest, Provisioner.Linked(arch, approved).Sha256);
        Assert.Empty(indexes.SelectMany(i => OsEditions.Parse(i, line + "\n" + line)));
    }

    [Fact]
    public async Task PublisherLookupRejectsWrongArchitectureRedirectsAndUntrustedPaths()
    {
        Assert.Empty(OsEditions.Indexes("https://wrong.example.org/", "x86_64"));
        Assert.Empty(OsEditions.Indexes("Kubuntu", "aarch64"));
        Assert.Empty(OsEditions.Indexes("Debian", "s390x"));
        var index = OsEditions.Indexes("Kubuntu https://wrong.example.org/", "x86_64").First();
        Assert.Equal("cdimage.ubuntu.com", index.Manifest.Host);
        foreach (string file in new[] { "kubuntu-26.04-desktop-arm64.iso", "ubuntu-26.04-desktop-amd64.iso",
            "../kubuntu-26.04-desktop-amd64.iso", "kubuntu-26.04-desktop-amd64.iso?key=1", "kubuntu-24.04-desktop-amd64.iso" })
            Assert.Empty(OsEditions.Parse(index, $"{Digest} *{file}"));
        var mirror = new Mirror("https://wrong.example.org/SHA256SUMS");
        using var client = new HttpClient(mirror);
        var result = await OsEditions.ReadAsync(index, default, client);
        Assert.Empty(result.Editions);
        Assert.True(result.Incomplete);
        Assert.Equal(1, mirror.Requests);
    }

    [Fact]
    public async Task InstallerPageMustBeCitedAndLookupRequiresCurrentAccess()
    {
        var ai = new Advisor
        {
            Links = ["https://debian.org/", "https://debian.org/versions"],
            Result = """
                {"results":[
                  {"name":"Debian 13 KDE","benefit":"Fast","tradeoff":"Large","requirements":"VM","source":"https://debian.org/","installPage":"https://debian.org/versions"},
                  {"name":"Debian 13 Xfce","benefit":"Fast","tradeoff":"Large","requirements":"VM","source":"https://debian.org/","installPage":"https://wrong.example.org/versions"}]}
                """
        };
        await using var services = Providers(ai);
        var discovery = new OsDiscovery(ai, services.GetRequiredService<IServiceScopeFactory>());
        var selected = (await discovery.AvailableAsync(default))!;
        var results = await discovery.AskAsync(Host, selected, "Compare Debian desktop environments", default);
        Assert.Equal(ai.Links[1], results.Items[0].InstallPage?.AbsoluteUri);
        Assert.Null(results.Items[1].InstallPage);
        Assert.All(results.Items, item => Assert.Null(item.Image));
        ai.Settings = ai.Settings with { IsEnabled = false };
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => discovery.EditionsAsync(selected, "Kubuntu", Host.Architecture, default));
        ai.Actor = null;
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => discovery.EditionsAsync(selected, "Kubuntu", Host.Architecture, default));
    }

    private sealed class Lists : HttpMessageHandler
    {
        public readonly TaskCompletionSource Ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Current, Older;
        public bool Fail;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            if (request.RequestUri!.AbsolutePath.Contains("/26.10/"))
                return new HttpResponseMessage(System.Net.HttpStatusCode.OK)
                {
                    Content = new StringContent($"{new string('c', 64)} *kubuntu-26.10-desktop-amd64.iso")
                };
            bool current = request.RequestUri!.AbsolutePath.Contains("/26.04/");
            if (current)
            {
                Interlocked.Increment(ref Current);
                await Ready.Task.WaitAsync(token);
            }
            else Interlocked.Increment(ref Older);
            var body = current
                ? Fail ? "missing" : $"{Digest} *kubuntu-26.04-desktop-amd64.iso"
                : $"{new string('b', 64)} *kubuntu-24.04-desktop-amd64.iso";
            return new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new StringContent(body) };
        }
    }

    [Fact]
    public async Task InstallersArriveIndependentlyAndOnlyMissingListsAreRetried()
    {
        var lists = new Lists { Fail = true };
        using var client = new HttpClient(lists);
        var ai = new Advisor();
        var clock = new SearchClock();
        await using var services = Providers(ai);
        var discovery = new OsDiscovery(ai, services.GetRequiredService<IServiceScopeFactory>(), new OsDiscoveryCache(clock));
        var selected = (await discovery.AvailableAsync(default))!;
        Task<OsEditions.Page> Read(bool force = false, Action<OsEditions.Page>? progress = null) =>
            discovery.EditionsAsync(selected, "Kubuntu", "x86_64", default, force, progress, client);
        var early = new TaskCompletionSource<OsEditions.Page>(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = Read(progress: page => early.TrySetResult(page));
        var joined = Read();
        Assert.NotEmpty((await early.Task.WaitAsync(TimeSpan.FromSeconds(2))).Editions);
        Assert.False(first.IsCompleted);
        lists.Ready.SetResult();
        Assert.True((await first).Incomplete);
        Assert.True((await joined).Incomplete);
        Assert.Equal((1, 1), (lists.Current, lists.Older));
        lists.Fail = false;
        Assert.Equal(3, (await Read()).Editions.Length);
        Assert.Equal((2, 1), (lists.Current, lists.Older));
        var hit = await discovery.EditionsAsync(selected, "Ubuntu KDE Plasma", "x86_64", default, client: client);
        Assert.True(hit.Cached);
        Assert.False(hit.Incomplete);
        Assert.Equal((2, 1), (lists.Current, lists.Older));
        lists.Fail = true;
        var stale = await Read(true);
        Assert.True(stale.Cached && stale.Incomplete);
        Assert.Equal(3, stale.Editions.Length);
        Assert.Equal((3, 2), (lists.Current, lists.Older));
        clock.Now += TimeSpan.FromMinutes(30);
        Assert.Equal(2, (await Read()).Editions.Length);
        Assert.Equal((4, 3), (lists.Current, lists.Older));
        Assert.Equal(0, ai.Searches);
    }

    [Fact]
    public async Task PublisherCompletionRechecksAccessAfterPartialResults()
    {
        var lists = new Lists();
        using var client = new HttpClient(lists);
        var ai = new Advisor();
        await using var services = Providers(ai);
        var discovery = new OsDiscovery(ai, services.GetRequiredService<IServiceScopeFactory>());
        var selected = (await discovery.AvailableAsync(default))!;
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            discovery.EditionsAsync(selected, "Kubuntu", "x86_64", default, progress: _ =>
            {
                ai.Actor = null;
                lists.Ready.SetResult();
            }, client: client));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            discovery.EditionsAsync(selected, "Kubuntu", "x86_64", default, client: client));
    }
}
