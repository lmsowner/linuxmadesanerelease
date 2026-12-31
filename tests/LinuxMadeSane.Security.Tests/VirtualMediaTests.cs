// Copyright (c) 2026 LMS Developer. See LICENSE.md.
using Microsoft.AspNetCore.Builder;
using System.Net;
using LinuxMadeSane.Core.Models;
using LinuxMadeSane.Infrastructure.Services;
using System.Text.Json;
using LinuxMadeSane.Application.Interfaces;
using LinuxMadeSane.Application.Services;
using LinuxMadeSane.Core.Abstractions;
using LinuxMadeSane.Core.Enums;
using LinuxMadeSane.Core.Models.Ai;
using LinuxMadeSane.Web.Services.Virtualisation;
using Microsoft.Extensions.DependencyInjection;

namespace LinuxMadeSane.Tests.Security;

public sealed partial class VirtualProvisionTests
{
    [Fact]
    public async Task DirectLinksPreservePublisherVerificationEvenWithoutAi()
    {
        foreach (var image in Provisioner.CatalogueFor(Host.Architecture))
        {
            var link = (image.DownloadBase ?? Provisioner.DebianUrl) + image.FileName + (image.ArchiveSha256 == null ? "" : ".xz");
            var result = await Provisioner.PrepareLinkAsync(Host, new(link, ""), default);
            Assert.Equal(new MediaRequest(image.Id) { FromLink = true }, result);
            await Assert.ThrowsAsync<InvalidOperationException>(() => Provisioner.PrepareLinkAsync(Host, new(link, Digest), default));
        }
    }

    [Fact]
    public async Task UserLinkCanBeReviewedAndRediscoveredWithoutRetainingUrl()
    {
        var link = new MediaLink("https://images.example.org/mirror/custom.iso?ticket=private", Digest.ToUpperInvariant());
        var media = Assert.IsType<MediaLink>(await Provisioner.PrepareLinkAsync(Host, link, default));
        var (_, review) = Provisioner.ReviewLink(Host, media);
        Assert.Contains("images.example.org", review);
        Assert.Contains(Digest, review);
        Assert.DoesNotContain("private", review + media);
        Assert.Throws<InvalidOperationException>(() => Provisioner.ReviewLink(Host with { FreeGiB = 4 }, media));
        var image = Provisioner.Linked(Host.Architecture, media);
        var folder = Directory.CreateTempSubdirectory();
        try
        {
            var saved = folder.CreateSubdirectory(image.Id);
            var file = Path.Combine(saved.FullName, image.FileName);
            File.WriteAllText(file, "placeholder");
            Assert.Equal(image, Assert.Single(Provisioner.Imported(folder.FullName)));
            File.WriteAllText(file + ".partial", "placeholder");
            Assert.Empty(Provisioner.Imported(folder.FullName));
        }
        finally { folder.Delete(true); }
        var disk = new MediaLink("https://images.example.org/linux.img", Digest, "cloud");
        Assert.Equal(disk, await Provisioner.PrepareLinkAsync(Host, disk, default));
        await Assert.ThrowsAsync<InvalidOperationException>(() => Provisioner.PrepareLinkAsync(Host, link with { Kind = "cloud" }, default));
        await Assert.ThrowsAsync<InvalidOperationException>(() => Provisioner.PrepareLinkAsync(Host, link with { Sha256 = "short" }, default));
        await Assert.ThrowsAsync<InvalidOperationException>(() => Provisioner.PrepareLinkAsync(Host, link with { Sha256 = "" }, default));
    }

    [Theory]
    [InlineData("http://example.org/linux.iso")]
    [InlineData("https://127.0.0.1/linux.iso")]
    [InlineData("https://[::1]/linux.iso")]
    [InlineData("https://name:password@example.org/linux.iso")]
    [InlineData("https://host.local/linux.iso")]
    [InlineData("https://images.example.org:5443/linux.iso")]
    [InlineData("https://images.example.org/no-extension")]
    [InlineData("https://images.example.org/a%2Fb.iso")]
    [InlineData("https://images.example.org/os.iso#fragment")]
    public async Task RejectUnsafeMedia(string url) =>
        await Assert.ThrowsAsync<InvalidOperationException>(() => Provisioner.PrepareLinkAsync(Host, new(url, Digest), default));

    [Fact]
    public void RequirePublicDnsAndUnambiguousChecksum()
    {
        IPAddress internet = IPAddress.Parse("1.1.1.1");
        Assert.True(MediaSource.Public([internet], []));
        Assert.False(MediaSource.Public([internet], [internet]));
        foreach (var ip in new[] { "10.0.0.2", "100.70.49.8", "169.254.169.254", "::1", "fc00::1", "::ffff:127.0.0.1" })
            Assert.False(MediaSource.Public([internet, IPAddress.Parse(ip)], []));
        Assert.Equal(Digest, MediaSource.Digest(Digest, "os.iso", true));
        Assert.Null(MediaSource.Digest(Digest, "os.iso", false));
        Assert.Equal(Digest, MediaSource.Digest(Digest + " *os.iso", "os.iso", false));
        Assert.Null(MediaSource.Digest(Digest + "  xos.iso", "os.iso", false));
        Assert.Null(MediaSource.Digest($"{Digest}  os.iso\n{Digest} *os.iso", "os.iso", false));
    }

    [Fact]
    public void RejectWebPagesAndDisksReferencingExternalFiles()
    {
        var header = new byte[32774];
        Assert.False(Provisioner.ValidHeader(header, "iso"));
        "CD001"u8.CopyTo(header.AsSpan(32769));
        Assert.True(Provisioner.ValidHeader(header, "iso"));
        Assert.False(Provisioner.ValidHeader(header, "disk"));
        new byte[] { 81, 70, 73, 251, 0, 0, 0, 3 }.CopyTo(header, 0);
        Assert.True(Provisioner.ValidHeader(header, "disk"));
        foreach (int index in new[] { 8, 16, 32, 36, 79 })
        {
            header[index] = 4;
            Assert.False(Provisioner.ValidHeader(header, "disk"));
            header[index] = 0;
        }
    }

    private sealed class Mirror(string redirect) : HttpMessageHandler
    {
        internal int Requests;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests++;
            if (Requests == 1)
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Redirect) { Headers = { Location = new Uri(redirect) } });
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([1, 2, 3]) });
        }
    }

    [Fact]
    public async Task RedirectsAreCheckedBeforeFollowingAndTransfersBounded()
    {
        var url = new Uri("https://images.example.org/a.iso");
        var blocked = new Mirror("https://localhost/a.iso");
        using var client = new HttpClient(blocked);
        await Assert.ThrowsAsync<InvalidOperationException>(() => MediaSource.FetchAsync(url, Stream.Null, 16, null, default, client));
        Assert.Equal(1, blocked.Requests);
        using var allowed = new HttpClient(new Mirror("https://public.example.org/a.iso"));
        using var output = new MemoryStream();
        await MediaSource.FetchAsync(url, output, 3, null, default, allowed);
        Assert.Equal(3, output.Length);
        await Assert.ThrowsAsync<InvalidOperationException>(() => MediaSource.FetchAsync(url, output, 2, null, default, allowed));
    }

    private sealed class Advisor : IAiProvider, IAiProviderSettingsStore, IAiProviderRegistry, IHostAdministrationContext, IWebResearchService, ISecretStore
    {
        internal Guid? Actor = Id;
        internal string Result = """{"results":[]}""";
        internal IAiProvider? Adapter;
        internal int Searches;
        internal readonly System.Collections.Concurrent.ConcurrentBag<string> Queries = [];
        internal string[] Links = ["https://alpinelinux.org/downloads/"];
        public Task<SearchWebToolResponse> SearchAsync(SearchWebToolRequest request, CancellationToken token)
        {
            Queries.Add(request.Query);
            Interlocked.Increment(ref Searches);
            return Task.FromResult(new SearchWebToolResponse(request.Query,
                Links.Select(l => new AiWebSearchResult("Project", l, "Requirements", new Uri(l).Host)).ToArray(), DateTimeOffset.UtcNow));
        }
        public Task<FetchWebPageToolResponse> FetchPageAsync(FetchWebPageToolRequest request, CancellationToken token)
        {
            Assert.Contains(OsDiscovery.Choices(Host), c => c.Website == request.Url);
            throw new HttpRequestException();
        }
        public Task<string?> ResolveSecretAsync(string id, CancellationToken token) => Task.FromResult<string?>("fixture");
        public Task<SecretReferenceMetadata?> GetMetadataAsync(string id, CancellationToken token) => throw new NotSupportedException();
        public Task<string> StoreSecretAsync(string value, string purpose, CancellationToken token) => throw new NotSupportedException();
        public Task DeleteSecretAsync(string id, CancellationToken token) => throw new NotSupportedException();
        internal AiProviderTurnRequest? Request;
        public string ProviderKey => "test";
        public AiProviderDefinition Definition => new(ProviderKey, Settings.ProviderType, "Fixture", "", false, false, RequiresApiKey: false);
        public AiProviderSettings Settings { get; set; } = new("test", AiProviderType.Custom, "Fixture", true, true,
            "https://provider.example.org", "model", false, false, "", "", "", default, default);
        public IReadOnlyList<AiModelDefinition> Models => [];
        public Task<Guid?> GetAdministratorIdAsync(CancellationToken token) => Task.FromResult(Actor);
        public Task<AiProviderTurnResult> ExecuteTurnAsync(AiProviderTurnRequest request,
            IProgress<AiProviderTextDelta>? progress, CancellationToken token)
        {
            Request = request;
            return Task.FromResult(new AiProviderTurnResult("", null, null, [new(Result)], []));
        }
        public Task<IReadOnlyList<AiProviderSettings>> ListAsync(CancellationToken token) => Task.FromResult<IReadOnlyList<AiProviderSettings>>([Settings]);
        public Task<AiProviderSettings?> GetAsync(string key, CancellationToken token) => throw new NotSupportedException();
        public Task SaveAsync(AiProviderSettings settings, CancellationToken token) => throw new NotSupportedException();
        public AiProviderDefinition? FindDefinition(AiProviderType type) => Definition;
        public Task<IAiProvider?> GetProviderAsync(string key, CancellationToken token) => Task.FromResult<IAiProvider?>(Adapter ?? this);
        public IReadOnlyList<AiProviderDefinition> ListSupportedProviders() => throw new NotSupportedException();
        public IReadOnlyList<AiProviderModelOption> ListModelCatalog(AiProviderType? type) => throw new NotSupportedException();
        public Task<IReadOnlyList<AiProviderSettings>> ListConfiguredProvidersAsync(CancellationToken token) => throw new NotSupportedException();
        public Task<IReadOnlyList<AiModelDefinition>> ListModelsAsync(string? key, CancellationToken token) => throw new NotSupportedException();
    }

    private static ServiceProvider Providers(Advisor ai) => new ServiceCollection().AddSingleton<IAiProviderRegistry>(ai)
        .AddSingleton<IWebResearchService>(ai).AddSingleton<IAiProviderSettingsStore>(ai)
        .AddSingleton<IAiPromptSanitizer, AiPromptSanitizer>().BuildServiceProvider();

    [Fact]
    public async Task OnlyAnEnabledProviderCanCompareLiveResultsWithoutToolsOrChangingLinks()
    {
        var ai = new Advisor();
        await using var services = Providers(ai);
        var discovery = new OsDiscovery(ai, services.GetRequiredService<IServiceScopeFactory>());
        var provider = Assert.IsType<OsProvider>(await discovery.AvailableAsync(default));
        Assert.Null(ai.Request);
        Assert.Equal(0, ai.Searches);
        ai.Result = """
            {"results":[{},null,{"name":"Bad","source":"https://alpinelinux.org/downloads/","benefit":"https://wrong.example","tradeoff":"link","requirements":"x"},
            {"name":"Alpine Linux Virtual 3.25.1","benefit":"Small server","tradeoff":"Fewer packages","requirements":"10 GB","source":"https://alpinelinux.org/downloads/","url":"https://wrong.example"},
            {"name":"Bad","source":"https://alpinelinux.org/downloads/","benefit":"<script>","tradeoff":"markup","requirements":"x"}]}
            """;
        var best = Assert.Single((await discovery.AskAsync(Host, provider, "Compare low memory server with 2 GiB RAM", default)).Items);
        Assert.NotNull(best.Image);
        Assert.Equal("Small server", best.Benefit);
        Assert.Equal("https://alpinelinux.org/downloads/", best.Website);
        Assert.Empty(ai.Request!.AvailableTools);
        Assert.Empty(ai.Request.AttachedServers);
        Assert.False(ai.Request.InternetResearchAllowed);
        var prompt = Assert.IsType<AiProviderMessageInputItem>(Assert.Single(ai.Request.InputItems)).Content;
        Assert.Contains("Compare low memory server with 2 GiB RAM", prompt);
        Assert.Contains("alpinelinux.org", prompt);
        Assert.DoesNotContain("Ubuntu Desktop", prompt);
        ai.Result = "broken";
        await Assert.ThrowsAnyAsync<JsonException>(() => discovery.AskAsync(Host, provider, "Compare minimal server options for a 1 GiB VM", default));
        ai.Settings = ai.Settings with { IsEnabled = false };
        Assert.Null(await discovery.AvailableAsync(default));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => discovery.AskAsync(Host, provider, "Compare minimal server options for a 1 GiB VM", default));
        ai.Settings = ai.Settings with { IsEnabled = true };
        ai.Actor = null;
        Assert.Null(await discovery.AvailableAsync(default));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => discovery.AskAsync(Host, provider, "Compare minimal server options for a 1 GiB VM", default));
    }

    [Fact]
    public async Task SearchReturnsStructuredSizesOnlyForUsableEstimates()
    {
        var ai = new Advisor
        {
            Links = ["https://kubuntu.org/", "https://www.home-assistant.io/", "https://alpinelinux.org/downloads/"],
            Result = """
                {"results":[
                  {"name":"Kubuntu","benefit":"Desktop","tradeoff":"Large","requirements":"UEFI","source":"https://kubuntu.org/","vcpus":3,"ramMiB":4096,"diskGiB":48},
                  {"name":"Home Assistant OS 18.4","benefit":"Home","tradeoff":"Dedicated","requirements":"UEFI","source":"https://www.home-assistant.io/","vcpus":1,"ramMiB":512,"diskGiB":8},
                  {"name":"Alpine","benefit":"Custom","tradeoff":"Check first","requirements":"Unknown","source":"https://alpinelinux.org/downloads/","vcpus":2,"ramMiB":"4096","diskGiB":32},
                  {"name":"Alpine Standard","benefit":"Specialist","tradeoff":"No VM","requirements":"Device","source":"https://alpinelinux.org/downloads/","vcpus":0,"ramMiB":0,"diskGiB":0}]}
                """
        };
        await using var services = Providers(ai);
        var discovery = new OsDiscovery(ai, services.GetRequiredService<IServiceScopeFactory>());
        var provider = (await discovery.AvailableAsync(default))!;
        var rows = (await discovery.AskAsync(Host, provider, "VM comparison", default)).Items;
        Assert.Equal(new ProvisionSize("Search", 3, 4096, 48), rows[0].Suggested);
        Assert.Equal(new ProvisionSize("Search", 2, 2048, 32), rows[1].Suggested);
        Assert.Null(rows[2].Suggested);
        Assert.Null(rows[3].Suggested);
        Assert.Null(rows[0].Image);
    }

    [Fact]
    public async Task DetailedResearchRanksTenSourcedEditionsWithoutFillingGapsFromTheCatalogue()
    {
        var ai = new Advisor();
        await using var services = Providers(ai);
        var discovery = new OsDiscovery(ai, services.GetRequiredService<IServiceScopeFactory>());
        var selected = (await discovery.AvailableAsync(default))!;
        string[] names = ["Mint Cinnamon", "Mint Xfce", "Kubuntu", "Alpine", "Debian 13", "Fedora", "Debian 13 KDE",
            "Kali Linux", "Home Assistant OS", "Debian 13 MATE", "Mint MATE"];
        string Official(string name) => $"https://{LinuxProject.Match(name)!.Hosts.First()}/";
        ai.Links = names.Select(Official).Distinct().ToArray();
        // Exercise a response larger than the old five-result limit.
        var rows = names.Select(name => new { name, benefit = new string('a', 155), tradeoff = new string('b', 155),
            requirements = new string('c', 230), source = Official(name) }).ToArray();
        ai.Result = JsonSerializer.Serialize(new { results = rows.Prepend(rows[0])
            .Prepend(rows[0] with { name = "Wrong source", source = "https://wrong.example.org/" }) });
        Assert.True(ai.Result.Length > 8192);
        var result = await discovery.AskAsync(Host, selected, "Compare 10 Linux desktops for 4 GiB RAM", default);
        Assert.Equal(names.Take(10), result.Items.Select(i => i.Name));
        Assert.Null(result.Items[1].Image);
        Assert.Equal(1, ai.Searches);
        var prompt = Assert.IsType<AiProviderMessageInputItem>(Assert.Single(ai.Request!.InputItems)).Content;
        Assert.Contains("Compare 10 Linux desktops for 4 GiB RAM", prompt);
        ai.Result = JsonSerializer.Serialize(new { results = rows.Take(2) });
        Assert.Equal(2, (await discovery.AskAsync(Host, selected, "Compare Mint desktops for my office", default)).Items.Length);
        Assert.Equal(2, ai.Searches);
    }

    [Fact]
    public async Task ExplicitRefreshRechecksSourcesAndOnlyReturnsSourcedSpecialistsForGaming()
    {
        var ai = new Advisor
        {
            Links = ["https://help.steampowered.com/en/support", "https://cachyos.org/guide",
                     "https://localhost/private", "https://files.example.org/disk.iso"],
            Result = """
                {"results":[
                  {"name":"Linux Mint 27 Cinnamon","benefit":"Desktop","tradeoff":"Generic","requirements":"PC","source":"https://cachyos.org/guide"},
                  {"name":"SteamOS","benefit":"Play Steam games","tradeoff":"Check device support","requirements":"Any PC","source":"https://help.steampowered.com/en/support"},
                  {"name":"CachyOS","benefit":"Games","tradeoff":"Needs graphics","requirements":"GPU","source":"https://cachyos.org/guide","image":"ubuntu","url":"https://wrong.example"},
                  {"name":"CachyOS","benefit":"Repeat","tradeoff":"GPU","requirements":"x","source":"https://cachyos.org/guide"},
                  {"name":"Made up","benefit":"x","tradeoff":"y","requirements":"z","source":"https://wrong.example/"},
                  {"name":"Local","benefit":"x","tradeoff":"y","requirements":"z","source":"https://localhost/private"}]}
                """
        };
        await using var services = Providers(ai);
        var discovery = new OsDiscovery(ai, services.GetRequiredService<IServiceScopeFactory>());
        var selected = (await discovery.AvailableAsync(default))!;
        const string task = "Compare gaming distros for a VM with 8 GiB RAM";
        var result = await discovery.AskAsync(Host, selected, task, default);
        Assert.Equal(["SteamOS", "CachyOS"], result.Items.Select(i => i.Name));
        Assert.Equal("For supported devices", result.Items[0].Requirements);
        Assert.Equal("https://cachyos.org/guide", result.Items[1].Website);
        Assert.All(result.Items, i => Assert.Null(i.Image));
        Assert.True((await discovery.AskAsync(Host, selected, task, default)).Cached);
        ai.Links = ["https://debian.org/"];
        Assert.Empty((await discovery.AskAsync(Host, selected, task, default, refresh: true)).Items);
        ai.Links = ["https://localhost/private", "https://files.example.org/disk.iso"];
        await Assert.ThrowsAsync<NoSearchSourcesException>(() => discovery.AskAsync(Host, selected, task, default, refresh: true));
        Assert.Equal(3, ai.Searches);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public async Task OpenAiRequiresACompletedSearchOnTheWire(bool completed, bool streaming)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var token = timeout.Token;
        using var server = Microsoft.AspNetCore.Builder.WebApplication.CreateBuilder().Build();
        server.Urls.Add("http://127.0.0.1:0");
        string? body = null;
        server.Run(async ctx =>
        {
            using var reader = new StreamReader(ctx.Request.Body);
            body = await reader.ReadToEndAsync(token);
            ctx.Response.ContentType = "application/json";
            var answer = """
                {"results":[{"name":"SteamOS","benefit":"Steam library","tradeoff":"Specific hardware","requirements":"See Valve","source":"https://help.steampowered.com/en/support"}]}
                """;
            var response = new
            {
                id = "resp_fixture", @object = "response", status = "completed", model = "fixture", created_at = 1750000000,
                output = new object[] {
                    new { type = "web_search_call", id = "ws_fixture", status = completed ? "completed" : "failed",
                        action = new { type = "search", query = "gaming", sources = new[] { new { type = "url", url = "https://help.steampowered.com/en/support" } } } },
                    new { type = "message", id = "msg_fixture", status = "completed", role = "assistant",
                        content = new[] { new { type = "output_text", text = answer, annotations = Array.Empty<object>() } } }
                }
            };
            if (!streaming)
            {
                await JsonSerializer.SerializeAsync(ctx.Response.Body, response, cancellationToken: token);
                return;
            }
            ctx.Response.ContentType = "text/event-stream";
            var check = new { type = "response.web_search_call.completed", sequence_number = 0,
                output_index = 0, item_id = "ws_fixture" };
            var delta = new { type = "response.output_text.delta", sequence_number = 1, item_id = "msg_fixture",
                output_index = 1, content_index = 0, delta = answer };
            var done = new { type = "response.completed", sequence_number = 2, response };
            await using var writer = new StreamWriter(ctx.Response.Body);
            if (completed) await writer.WriteAsync($"event: {check.type}\ndata: {JsonSerializer.Serialize(check)}\n\n");
            await writer.WriteAsync($"event: {delta.type}\ndata: {JsonSerializer.Serialize(delta)}\n\n");
            await writer.WriteAsync($"event: {done.type}\ndata: {JsonSerializer.Serialize(done)}\n\n");

        });
        await server.StartAsync(token);
        var ai = new Advisor();
        ai.Settings = ai.Settings with { ProviderType = AiProviderType.OpenAi, ToolUseEnabled = true, StreamingEnabled = streaming, BaseUrl = server.Urls.Single() };
        ai.Adapter = new OpenAiAiProvider(ai.ProviderKey, ai.Definition, ai.Settings, [], ai);
        await using var services = Providers(ai);
        var discovery = new OsDiscovery(ai, services.GetRequiredService<IServiceScopeFactory>());
        var selected = (await discovery.AvailableAsync(token))!;
        string[] names = [];
        int checks = 0;
        const string question = "Compare gaming distros for a VM with 8 GiB RAM without Lutris or Flatpak";
        var ask = discovery.AskAsync(Host, selected, question, token, preview: rows => names = rows, checks: count => checks = count);
        if (completed)
            Assert.Equal("help.steampowered.com", Assert.Single((await ask).Items).Source!.Host);
        else
            await Assert.ThrowsAsync<InvalidOperationException>(() => ask);
        Assert.Equal(completed && streaming ? 1 : 0, checks);
        if (streaming) Assert.Equal(["SteamOS"], names);
        else Assert.Empty(names);
        Assert.Equal(0, ai.Searches);
        Assert.Contains(question, body);
        using var doc = JsonDocument.Parse(body!);
        var request = doc.RootElement;
        Assert.Equal("required", request.GetProperty("tool_choice").GetString());
        Assert.False(request.GetProperty("store").GetBoolean());
        Assert.Contains("web_search_call.action.sources", request.GetProperty("include").ToString());
        var tool = Assert.Single(request.GetProperty("tools").EnumerateArray());
        Assert.Equal("web_search", tool.GetProperty("type").GetString());
        Assert.False(tool.TryGetProperty("user_location", out _));
        var domains = tool.GetProperty("filters").GetProperty("allowed_domains").EnumerateArray().Select(x => x.GetString()).ToArray();
        Assert.Contains("linuxbasecamp.com", domains);
        Assert.Contains("distrowatch.com", domains);
        Assert.Contains("wiki.archlinux.org", domains);
        Assert.Contains("help.steampowered.com", domains);
        Assert.InRange(domains.Length, 1, 100);
        Assert.Equal("json_schema", request.GetProperty("text").GetProperty("format").GetProperty("type").GetString());
    }
}
