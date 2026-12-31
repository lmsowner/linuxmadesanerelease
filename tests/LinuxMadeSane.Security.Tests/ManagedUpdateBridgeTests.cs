// Copyright (c) 2026 LMS Developer. See LICENSE.md.
using System.Net;
using System.Net.Http.Json;
using LinuxMadeSane.Web.Services;

namespace LinuxMadeSane.Tests.Security;

public sealed class ManagedUpdateBridgeTests
{
    private const string Installed = "v2026.12.27.08.59";
    private const string Next = "v2026.12.30.11.06";
    private static readonly Uri Origin = new("http://127.0.0.1:5080/");

    [Theory]
    [InlineData("stable")]
    [InlineData("development")]
    public async Task ManagedDateBuildUsesItsOwnCheckAndUniqueGrants(string channel)
    {
        var handler = new Peer(channel);
        using var client = new HttpClient(handler);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        var result = await RemoteLmsSshTunnelService.UpdateThroughTunnelAsync(client, Origin, timeout.Token, allowExistingUpdater: true);
        Assert.Equal(ApplicationUpdateState.Completed, result!.State);
        Assert.Equal(Next, result.CurrentVersion);
        Assert.Equal(1, handler.Installs);
        Assert.Equal(2, handler.Grants);
    }

    [Theory]
    [InlineData("disabled")]
    [InlineData("older")]
    [InlineData("switched")]
    [InlineData("failed")]
    [InlineData("signed-false")]
    [InlineData("preview")]
    [InlineData("unapproved")]
    [InlineData("unavailable")]
    [InlineData("semver")]
    [InlineData("migration")]
    public async Task InvalidOrUnconfirmedOfferCannotInstall(string mode)
    {
        var handler = new Peer(mode == "preview" ? "preview" : "development", mode);
        using var client = new HttpClient(handler);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            RemoteLmsSshTunnelService.UpdateThroughTunnelAsync(client, Origin, timeout.Token, allowExistingUpdater: mode != "unapproved"));
        Assert.Equal(0, handler.Installs);
    }

    [Fact]
    public async Task UnchangedReleaseNeedsNoInstallGrant()
    {
        var handler = new Peer("stable","current");
        using var client = new HttpClient(handler);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        var status = await RemoteLmsSshTunnelService.UpdateThroughTunnelAsync(client, Origin, timeout.Token, allowExistingUpdater: true);
        Assert.Equal(ApplicationUpdateState.UpToDate, status!.State);
        Assert.Equal(1, handler.Grants);
        Assert.Equal(0, handler.Installs);
    }

    [Fact]
    public async Task SignedFailureCannotEnterDateBuildProtocol()
    {
        var handler = new Peer("stable","signed");
        using var client = new HttpClient(handler);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            RemoteLmsSshTunnelService.UpdateThroughTunnelAsync(client, Origin, timeout.Token, allowExistingUpdater: true));
        Assert.Equal(0, handler.Checks);
        Assert.Equal(1, handler.Installs);
    }

    private sealed class Peer(string channel, string mode = "available") : HttpMessageHandler
    {
        public int Installs, Grants, Checks;
        private static HttpResponseMessage Json(object data) => new(HttpStatusCode.OK) { Content = JsonContent.Create(data) };

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Assert.Equal(Origin.Host, request.RequestUri!.Host);
            var path = request.RequestUri.AbsolutePath;
            if (path == "/healthz")
            {
                var body = new Dictionary<string,object>
                {
                    ["status"]="ok", ["name"]="Linux Made Sane", ["product"]="linux-made-sane",
                    ["version"]=mode=="semver" ? "1.2.3" : Installs > 0 ? Next : Installed, ["releaseChannel"]=channel,
                    ["supportsManagedUpdates"]=mode!="disabled"
                };
                if (mode is "signed" or "signed-false") body["signedCeUpdates"] = mode == "signed";
                return Json(body);
            }
            Assert.Equal(HttpMethod.Post, request.Method);
            if (path == "/internal/lms-tunnel/grants") return Json(new RemoteLmsTunnelGrantResponse(
                $"fixture-{++Grants}", DateTimeOffset.UtcNow.AddMinutes(1)));
            var grant = await request.Content!.ReadFromJsonAsync<RemoteLmsUpdateRequest>(cancellationToken: token);
            Assert.Equal($"fixture-{Grants}", grant!.Token);
            if (path == "/internal/lms-tunnel/update/check")
            {
                Checks++;
                return Json(new { currentVersion=Installed, channel=mode=="switched" ? "stable" : channel,
                    latestVersion=mode switch { "older"=>"v2026.12.15.08.00", "migration"=>"1.0.0", "current"=>Installed, _=>Next },
                    isUpdateAvailable=mode is not ("current" or "unavailable"), checkSucceeded=mode!="failed" });
            }
            Assert.Equal("/internal/lms-tunnel/update", path);
            Installs++;
            return Json(new { state=(int)(mode=="signed" ? ApplicationUpdateState.Failed : ApplicationUpdateState.Installing),
                currentVersion=Installed, latestVersion=Next, edition="community", channel, logLines=Array.Empty<string>() });
        }
    }
}
