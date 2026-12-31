// Copyright (c) 2026 LMS Developer. See LICENSE.md.
using Xunit.Abstractions;
using System.Diagnostics;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using LinuxMadeSane.Core.Abstractions;
using LinuxMadeSane.Web.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace LinuxMadeSane.Tests.Security;

[CollectionDefinition("CE updater", DisableParallelization = true)]
public sealed class CeUpdateCollection;

[Collection("CE updater")]
public sealed class CeReleaseTests(ITestOutputHelper output)
{
    [Theory]
    [InlineData("v2026.12.30.09.01", "v2026.12.30.09.00", true)]
    [InlineData("v2026.12.31.14.07", "v2026.12.30.09.00", true)]
    [InlineData("v2026.12.30.09.00", "v2026.12.31.14.07", false)]
    [InlineData("v2026.12.31.14.07", "v2026.12.31.14.07", false)]
    [InlineData("1.9.0", "v2026.12.30.09.00", false)]
    [InlineData("v2026.12.30.09.00", "unknown", false)]
    public void OrdersByDateVersion(string next, string current, bool expected) =>
        Assert.Equal(expected, ApplicationUpdateVersionComparer.IsNewer(next, current));

    private sealed class Scratch : IDisposable
    {
        public string FullName { get; } = Directory.CreateTempSubdirectory().FullName;
        public void Dispose() => Directory.Delete(FullName, true);
    }

    private sealed class Options : IOptionsMonitor<ApplicationUpdateOptions>
    {
        public ApplicationUpdateOptions CurrentValue { get; } = new() { Enabled = false };
        public ApplicationUpdateOptions Get(string? name) => CurrentValue;
        public IDisposable? OnChange(Action<ApplicationUpdateOptions, string?> listener) => null;
    }

    private sealed class Actor(Guid? id) : IHostAdministrationContext
    {
        public Task<Guid?> GetAdministratorIdAsync(CancellationToken token = default) => Task.FromResult(id);
    }

    private sealed class Feed : HttpMessageHandler
    {
        public readonly Dictionary<string, byte[]> Data = new();
        public int Calls;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Calls++;
            return Task.FromResult(Data.TryGetValue(request.RequestUri!.AbsoluteUri, out var bytes)
                ? new HttpResponseMessage(HttpStatusCode.OK) { RequestMessage = request, Content = new ByteArrayContent(bytes) }
                : new HttpResponseMessage(HttpStatusCode.NotFound) { RequestMessage = request });
        }

        internal void Publish(SignedCeRelease release, RSA key)
        {
            var url = SignedCeRelease.Base + release.Channel + ".json";
            Data[url] = JsonSerializer.SerializeToUtf8Bytes(release, JsonSerializerOptions.Web);
            Data[url + ".sig"] = key.SignData(Data[url], HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        }
    }

    private static SignedCeRelease Release(string version, string channel = "stable", long sequence = 1)
    {
        var rid = SignedCeRelease.Rid;
        return new(1, "Linux Made Sane", "CE", channel, version, new string('a', 32),
            DateTimeOffset.UtcNow, "Test release", channel == "stable",
            channel == "stable" ? ApplicationUpdateVersionComparer.SourceTreeUrl(version) : null,
            "0.0.0", 1, sequence, [new(rid, $"{SignedCeRelease.Base}{version}/lms-ce-{version}-{rid}.tar.gz", new string('a', 64), 123)]);
    }

    [Fact]
    public void StrictChannelSchemaAndArchitecture()
    {
        var valid = Release("v2026.12.30.09.00");
        valid.Validate(CeChannel.Stable);
        foreach (var bad in new[]
        {
            valid with { SchemaVersion = 2 }, valid with { DatabaseSchemaVersion = 2 }, valid with { Edition = "Pro" },
            valid with { SourceUrl = null }, valid with { Sequence = 0 }, Release("1.9.0-preview.1"),
            valid with { Artifacts = [valid.Artifacts[0] with { Url = "https://example.org/package.tar.gz" }] },
            valid with { Artifacts = [valid.Artifacts[0], valid.Artifacts[0]] }
        }) Assert.Throws<InvalidDataException>(() => bad.Validate(CeChannel.Stable));
        foreach (var bad in new[] { "1.9.0", "1.9.0-preview.1", "v2026.12.31.14.07-preview.1", "2026.12.31.14.07" })
            Assert.Throws<InvalidDataException>(() => Release(bad, "preview").Validate(CeChannel.Preview));
        Release("v2026.12.31.14.07", "preview").Validate(CeChannel.Preview);
        Assert.Throws<InvalidDataException>(() => valid.ForRuntime("wrong"));
        Assert.False((valid with { MinimumUpgradeVersion = "v2026.12.30.09.01" }).CanUpgrade("v2026.12.30.09.00"));
        Assert.False(valid.CanUpgrade("v2026.12.30.09.00"));
        Assert.True(Release("v2026.12.31.14.07").CanUpgrade("v2026.12.30.09.00"));
    }

    [Fact]
    public async Task ConfirmationIsExplicitAndDoesNotScheduleAnUpgrade()
    {
        using var temp = new Scratch();
        var file = Path.Combine(temp.FullName, "update-channel.json");
        var store = new ApplicationReleaseChannel(file);
        using var feed = new Feed();
        using var http = new HttpClient(feed);
        var options = new Options();
        var service = new ApplicationUpdateService(http, options, NullLogger<ApplicationUpdateService>.Instance, store);
        Assert.Equal("stable", service.GetStatus().Channel);
        foreach (var state in new[] { "{", "{}", """{"channel":"stable"}""", """{"channel":"development"}""",
                     """{"channel":"preview"}""", """{"channel":"abc","previewConfirmed":true}""" })
        {
            File.WriteAllText(file, state);
            Assert.Equal(CeChannel.Stable, store.Read());
        }
        var admin = new Actor(Guid.Empty);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => service.SelectChannelAsync(CeChannel.Preview, true, new Actor(null)));
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.SelectChannelAsync(CeChannel.Preview, false, admin));
        await service.SelectChannelAsync(CeChannel.Preview, true, admin);
        Assert.Equal(CeChannel.Preview, new ApplicationReleaseChannel(file).Read());
        Assert.False(service.GetStatus().InstallAutomatically);
        Assert.False(service.GetStatus().ScheduledChecksEnabled);
        await service.SelectChannelAsync(CeChannel.Stable, false, admin);
        Assert.Equal(CeChannel.Stable, new ApplicationReleaseChannel(file).Read());
        Assert.Equal(0, feed.Calls);
    }

    [Fact]
    public async Task HostsDistinguishMissingKeysFromUnavailableAndUntrustedReleases()
    {
        using var temp = new Scratch();
        using var feed = new Feed();
        using var client = new HttpClient(feed);
        var store = new ApplicationReleaseChannel(Path.Combine(temp.FullName, "update-channel.json"));
        var updates = new ApplicationUpdateService(client, new Options(), NullLogger<ApplicationUpdateService>.Instance, store)
            { KeyRoot = temp.FullName };
        var hosts = new LmsHostUpdateAvailabilityService(client, NullLogger<LmsHostUpdateAvailabilityService>.Instance, updates);
        Assert.True((await hosts.CheckLatestVersionAsync()).UpdateKeysMissing);
        var path = Directory.CreateDirectory(Path.Combine(temp.FullName, "stable"));
        Assert.True((await hosts.CheckLatestVersionAsync()).UpdateKeysMissing);
        Assert.True((await hosts.CheckLatestVersionAsync(channel: "preview")).UpdateKeysMissing);
        Assert.Equal(0, feed.Calls);
        using var trusted = RSA.Create(2048);
        File.WriteAllText(Path.Combine(path.FullName, "key.pem"), trusted.ExportSubjectPublicKeyInfoPem());
        var unavailable = await hosts.CheckLatestVersionAsync();
        Assert.False(unavailable.UpdateKeysMissing);
        Assert.False(unavailable.HasVersion);
        using var other = RSA.Create(2048);
        feed.Publish(Release("v2026.12.30.09.00"), other);
        var rejected = await hosts.CheckLatestVersionAsync();
        Assert.False(rejected.HasVersion);
        Assert.False(rejected.UpdateKeysMissing);
        feed.Publish(Release("v2026.12.30.09.00"), trusted);
        Assert.Equal("v2026.12.30.09.00", (await hosts.CheckLatestVersionAsync()).Version);
    }

    [Fact]
    public async Task ChecksAuthenticateBeforeUseAndRejectReplayEvenAfterRestart()
    {
        using var temp = new Scratch();
        using var stable = RSA.Create(2048);
        using var preview = RSA.Create(2048);
        using var feed = new Feed();
        using var client = new HttpClient(feed);
        var options = new Options();
        var file = Path.Combine(temp.FullName, "update-channel.json");
        ApplicationUpdateService Start() => new(client, options, NullLogger<ApplicationUpdateService>.Instance, new ApplicationReleaseChannel(file))
            { KeyRoot = temp.FullName };
        foreach (var (channel, key) in new[] { ("stable", stable), ("preview", preview) })
            File.WriteAllText(Path.Combine(Directory.CreateDirectory(Path.Combine(temp.FullName, channel)).FullName, "key.pem"), key.ExportSubjectPublicKeyInfoPem());

        var service = Start();
        feed.Publish(Release("v2026.12.30.09.00"), stable);
        feed.Publish(Release("v2026.12.30.10.00", "preview"), preview);
        var status = await service.CheckForUpdatesAsync();
        Assert.Equal("v2026.12.30.09.00", status.LatestVersion);
        Assert.Equal(2, feed.Calls);
        await service.SelectChannelAsync(CeChannel.Preview, true, new Actor(Guid.Empty));
        Assert.Equal("v2026.12.30.10.00", (await service.CheckForUpdatesAsync()).LatestVersion);
        feed.Publish(Release("v2026.12.31.14.07", sequence: 2), stable);
        Assert.Equal("v2026.12.31.14.07", (await service.CheckForUpdatesAsync()).LatestVersion);
        feed.Publish(Release("v2026.12.31.15.00", sequence: 3), preview);
        var failed = await service.CheckForUpdatesAsync();
        Assert.Equal(ApplicationUpdateState.Failed, failed.State);
        Assert.False(failed.IsUpdateAvailable);
        Assert.Null(failed.SourceUrl);
        feed.Publish(Release("v2026.12.30.09.00"), stable);
        Assert.Equal(ApplicationUpdateState.Failed, (await Start().CheckForUpdatesAsync()).State);
        feed.Publish(Release("v2026.12.31.15.00", sequence: 2), stable);
        Assert.Equal(ApplicationUpdateState.Failed, (await Start().CheckForUpdatesAsync()).State);
        feed.Publish(Release("v2026.12.31.15.00", sequence: 3), stable);
        feed.Data[SignedCeRelease.Url(CeChannel.Stable)][0] ^= 0x01;
        Assert.Equal(ApplicationUpdateState.Failed, (await Start().CheckForUpdatesAsync()).State);
    }

    [Fact]
    public void FeedbackCanOnlyIncludeAValidatedPreviewVersion()
    {
        Assert.Empty(CeFeedback.Draft("1.0.0-preview.1+host.internal"));
        Assert.Empty(CeFeedback.Draft("v2026.12.31.14.07\n10.1.2.3"));
        var draft = CeFeedback.Draft("v2026.12.31.14.07");
        Assert.Contains("v2026.12.31.14.07", draft);
        Assert.DoesNotContain(Environment.MachineName, draft);
        Assert.Contains("Expected result", draft);
    }

    [Fact]
    public async Task RepeatedSignedChecksBoundRetainedState()
    {
        using var temp = new Scratch();
        using var key = RSA.Create(2048);
        using var feed = new Feed();
        using var client = new HttpClient(feed);
        var file = Path.Combine(temp.FullName, "update-channel.json");
        var service = new ApplicationUpdateService(client, new Options(), NullLogger<ApplicationUpdateService>.Instance, new ApplicationReleaseChannel(file))
            { KeyRoot = temp.FullName };
        File.WriteAllText(Path.Combine(Directory.CreateDirectory(Path.Combine(temp.FullName, "stable")).FullName, "key.pem"), key.ExportSubjectPublicKeyInfoPem());
        feed.Publish(Release("v2026.12.31.14.07") with { ReleaseNotes = new string('x', 10000) }, key);
        using var process = Process.GetCurrentProcess();
        for (var index = 0; index < 20; index++) await service.CheckForUpdatesAsync();
        var firstNotes = new WeakReference(service.GetStatus().ReleaseNotes!);
        var start = GC.GetTotalMemory(true);
        var rss = process.WorkingSet64;
        var vm = process.VirtualMemorySize64;
        long peak = rss;
        for (var index = 0; index < 250; index++)
        {
            var result = await service.CheckForUpdatesAsync();
            Assert.NotEqual(ApplicationUpdateState.Failed, result.State);
            if (index % 10 == 0) { process.Refresh(); peak = Math.Max(peak, process.WorkingSet64); }
        }
        var end = GC.GetTotalMemory(true);
        process.Refresh();
        output.WriteLine($"250 signed checks, bytes. Managed {start} -> {end}. RSS {rss} -> {process.WorkingSet64}, sampled peak {peak}. Virtual {vm} -> {process.VirtualMemorySize64}.");
        // The full test host also owns other suites' allocations. Check retention
        // of this updater's own parsed payload directly, independently of host GC noise.
        Assert.False(firstNotes.IsAlive);
        Assert.InRange(service.GetStatus().LogLines.Count, 1, 180);
    }
}
