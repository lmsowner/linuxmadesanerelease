// Copyright (c) 2026 LMS Developer. All rights reserved.
// Applicable licence and release scope: see LICENSE.md for details.

using System.Text.Json;
using LinuxMadeSane.Core.Abstractions;
using LinuxMadeSane.Core.Models;
using LinuxMadeSane.Core.Models.Ai;
using LinuxMadeSane.Core.Versioning;
using Microsoft.Extensions.Options;

namespace LinuxMadeSane.Web.Services;

public enum LmsHostUpdateAvailabilityState
{
    Current,
    UpdateAvailable,
    Unknown
}

public sealed record LmsHostUpdateAvailability(
    Guid HostId,
    LmsHostUpdateAvailabilityState State,
    string InstalledVersion,
    string LatestVersion,
    string Detail)
{
    public string? ReleaseChannel { get; init; }
    public string? VerifiedDirectBaseUrl { get; init; }
    public bool IsUpdateAvailable => State == LmsHostUpdateAvailabilityState.UpdateAvailable;
    public bool? DirectWebReachable { get; init; }
    public bool IsDirectWebAvailable => DirectWebReachable == true;
}

public sealed record LmsHostWebAccessStatus(
    Guid HostId,
    bool IsDirectWebAvailable,
    string InstalledVersion,
    string Detail);

public sealed record LmsLatestVersionCheck(string Version, string Failure)
{
    public bool HasVersion => !string.IsNullOrWhiteSpace(Version);
}

public sealed class LmsHostUpdateAvailabilityService(
    HttpClient httpClient,
    IOptionsMonitor<ApplicationUpdateOptions> optionsMonitor,
    ILogger<LmsHostUpdateAvailabilityService> logger,
    ApplicationUpdateService? localUpdates = null,
    IServiceScopeFactory? scopes = null,
    LmsWebUiProbe? webProbe = null)
{
    private readonly System.Collections.Concurrent.ConcurrentDictionary<Guid, string> hostChannels = new();
    private readonly System.Collections.Concurrent.ConcurrentDictionary<Guid, bool> hostWebAccess = new();
    private readonly System.Collections.Concurrent.ConcurrentDictionary<Guid, string> directBaseUrls = new();
    public string? GetDirectBaseUrl(Guid hostId) => directBaseUrls.GetValueOrDefault(hostId);
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private static readonly TimeSpan ManifestTimeout = TimeSpan.FromSeconds(8);
    private readonly LmsWebUiProbe ui = webProbe ?? new LmsWebUiProbe(httpClient);

    public async Task<IReadOnlyDictionary<Guid, LmsHostUpdateAvailability>> CheckHostsAsync(
        IReadOnlyCollection<ManagedHost> hosts,
        CancellationToken cancellationToken = default)
    {
        if (hosts.Count == 0)
        {
            return new Dictionary<Guid, LmsHostUpdateAvailability>();
        }

        var latestVersionCheck = await CheckLatestVersionAsync(cancellationToken);

        var development = new Lazy<Task<LmsLatestVersionCheck>>(
            () => CheckLatestVersionAsync(cancellationToken, "development"));
        var work = hosts
            .Where(ManagedHostCapabilities.IsLmsHost)
            .Select(host => CheckHostAsync(host, latestVersionCheck, cancellationToken, development))
            .ToArray();

        var results = await Task.WhenAll(work);
        return results.ToDictionary(result => result.HostId);
    }

    // Resolve the page cache on the circuit. Worker threads only share HTTP
    // manifest tasks, never the circuit's authentication or database services.
    internal List<Task<LmsHostUpdateAvailability>> PageChecks(
        IReadOnlyCollection<ManagedHost> hosts, PageStatusCache cache, CancellationToken token)
    {
        var stable = new Lazy<Task<LmsLatestVersionCheck>>(() => CheckLatestVersionAsync(token));
        var development = new Lazy<Task<LmsLatestVersionCheck>>(() => CheckLatestVersionAsync(token, "development"));
        return hosts.Select(CheckRow).ToList();

        async Task<LmsHostUpdateAvailability> CheckRow(ManagedHost host)
        {
            var key = host with { LastSeenUtc = null, LastConnectionTestStatus = default, OperatingStatus = default };
            try
            {
                return await cache.GetAsync("hosts", ("update", key), async () =>
                    await CheckHostAsync(host, await stable.Value, token, development),
                    result => result.State != LmsHostUpdateAvailabilityState.Unknown);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Version check failed for LMS host {HostId}", host.Id);
                return new(host.Id, LmsHostUpdateAvailabilityState.Unknown, "Unknown", "Unknown",
                    "Version check failed for this host. Refresh Hosts to retry.");
            }
        }
    }

    public async Task<LmsLatestVersionCheck> CheckLatestVersionAsync(CancellationToken cancellationToken = default, string channel = "stable")
    {
        try
        {
            return new LmsLatestVersionCheck(await GetLatestVersionAsync(cancellationToken, channel), string.Empty);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            var failure = SimplifyFailureMessage(ex);
            logger.LogDebug(ex, "LMS release manifest check failed.");
            return new LmsLatestVersionCheck(string.Empty, failure);
        }
    }

    public async Task<IReadOnlyDictionary<Guid, LmsHostWebAccessStatus>> CheckDirectWebAccessAsync(
        IReadOnlyCollection<ManagedHost> hosts,
        CancellationToken cancellationToken = default)
    {
        if (hosts.Count == 0)
        {
            return new Dictionary<Guid, LmsHostWebAccessStatus>();
        }

        var work = hosts
            .Where(ManagedHostCapabilities.IsLmsHost)
            .Select(host => CheckDirectWebAccessAsync(host, cancellationToken))
            .ToArray();

        var results = await Task.WhenAll(work);
        return results.ToDictionary(result => result.HostId);
    }

    public async Task<LmsHostWebAccessStatus> CheckDirectWebAccessAsync(
        ManagedHost host,
        CancellationToken cancellationToken = default)
    {
        if (AiLocalMachine.IsLocalMachine(host.Id))
        {
            return new LmsHostWebAccessStatus(
                host.Id,
                true,
                LinuxMadeSaneBuildVersion.GetCurrent(typeof(Program).Assembly),
                "Local LMS web UI is available.");
        }

        var status = await ui.CheckAsync(host, cancellationToken);
        if (status.Available) directBaseUrls[host.Id] = status.Origin!.ToString();
        else directBaseUrls.TryRemove(host.Id, out _);
        return new(host.Id, status.Available, status.Version.Length == 0 ? "Unknown" : status.Version,
            status.Available ? "LMS web UI opened." : status.AccessDenied ? "LMS denied access to the web UI." : BuildDirectWebUnavailableDetail());
    }

    // The SSH fallback reads installed metadata and can connect synchronously.
    public Task<LmsHostUpdateAvailability> CheckHostAsync(
        ManagedHost host,
        LmsLatestVersionCheck latestVersionCheck,
        CancellationToken cancellationToken,
        Lazy<Task<LmsLatestVersionCheck>>? development = null) =>
        Task.Run(() => CheckHostCoreAsync(host, latestVersionCheck, cancellationToken, development), cancellationToken);

    private async Task<LmsHostUpdateAvailability> CheckHostCoreAsync(
        ManagedHost host,
        LmsLatestVersionCheck latestVersionCheck,
        CancellationToken cancellationToken,
        Lazy<Task<LmsLatestVersionCheck>>? development)
    {
        var installedVersion = AiLocalMachine.IsLocalMachine(host.Id)
            ? LinuxMadeSaneBuildVersion.GetCurrent(typeof(Program).Assembly)
            : await ProbeRemoteInstalledVersionAsync(host, cancellationToken, allowSshFallback: true);

        var channel = AiLocalMachine.IsLocalMachine(host.Id)
            ? localUpdates?.GetStatus().Channel ?? "stable"
            : hostChannels.GetValueOrDefault(host.Id, "stable");
        if (channel == "development")
            latestVersionCheck = await (development?.Value ?? CheckLatestVersionAsync(cancellationToken, channel));
        return BuildAvailability(
            host.Id,
            installedVersion,
            latestVersionCheck.Version,
            latestVersionCheck.Failure) with { VerifiedDirectBaseUrl = GetDirectBaseUrl(host.Id), ReleaseChannel = AiLocalMachine.IsLocalMachine(host.Id) ? channel : hostChannels.GetValueOrDefault(host.Id), DirectWebReachable = AiLocalMachine.IsLocalMachine(host.Id) || hostWebAccess.GetValueOrDefault(host.Id) };
    }

    public static LmsHostUpdateAvailability BuildAvailability(
        Guid hostId,
        string installedVersion,
        string latestVersion,
        string latestVersionFailure)
    {
        if (string.IsNullOrWhiteSpace(installedVersion))
        {
            return new LmsHostUpdateAvailability(
                hostId,
                LmsHostUpdateAvailabilityState.Unknown,
                "Unknown",
                FirstNonBlank(latestVersion, "Unknown") ?? "Unknown",
                BuildDirectWebUnavailableDetail());
        }

        if (string.IsNullOrWhiteSpace(latestVersion))
        {
            return new LmsHostUpdateAvailability(
                hostId,
                LmsHostUpdateAvailabilityState.Unknown,
                installedVersion,
                "Unknown",
                BuildLatestVersionUnavailableDetail(installedVersion, latestVersionFailure));
        }

        var state = ApplicationUpdateVersionComparer.IsNewer(latestVersion, installedVersion)
            ? LmsHostUpdateAvailabilityState.UpdateAvailable
            : LmsHostUpdateAvailabilityState.Current;
        var detail = state == LmsHostUpdateAvailabilityState.UpdateAvailable
            ? $"{installedVersion} -> {latestVersion}"
            : installedVersion;

        return new LmsHostUpdateAvailability(
            hostId,
            state,
            installedVersion,
            latestVersion,
            detail);
    }

    private async Task<string> GetLatestVersionAsync(CancellationToken cancellationToken, string channel = "stable")
    {
        var manifestUrl = NormalizeAbsoluteUrl(
            optionsMonitor.CurrentValue.ManifestUrl,
            "https://www.linuxmadesane.com/api/downloads/manifest");

        using var requestCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        requestCts.CancelAfter(ManifestTimeout);

        using var response = await httpClient.GetAsync(ApplicationReleaseChannel.Url(manifestUrl, channel), requestCts.Token);
        if ((int)response.StatusCode == 429)
        {
            var delay = response.Headers.RetryAfter?.Delta ?? TimeSpan.FromMinutes(1);
            throw new HttpRequestException($"Release checks are busy. Refresh Hosts in {Math.Clamp(Math.Ceiling(delay.TotalSeconds),1,3600)} seconds.");
        }
        response.EnsureSuccessStatusCode();
        await using var stream = await response.Content.ReadAsStreamAsync(requestCts.Token);
        var manifest = await JsonSerializer.DeserializeAsync<ReleaseManifestDto>(stream, JsonOptions, requestCts.Token);
        if (manifest is null)
        {
            throw new InvalidOperationException("The release manifest was empty.");
        }

        return (manifest.Channel is not null ? manifest.LatestCommunityVersion : FirstNonBlank(
            manifest.LatestCommunityVersion,
            manifest.LatestVersion)) ?? throw new InvalidOperationException("The release manifest did not include a latest version.");
    }

    private async Task<string> ProbeRemoteInstalledVersionAsync(
        ManagedHost host,
        CancellationToken cancellationToken, bool allowSshFallback = false)
    {
        var webVersion = string.Empty;
        hostWebAccess[host.Id] = false;
        hostChannels.TryRemove(host.Id, out _);
        directBaseUrls.TryRemove(host.Id, out _);
        if (scopes != null && allowSshFallback)
        {
            using var scope = scopes.CreateScope();
            if (scope.ServiceProvider.GetService<LmsManagementStore>()?.Enrolled(host.Id) == true)
            {
                try
                {
                    var peer = await scope.ServiceProvider.GetRequiredService<LmsManagementLinks>().ProbeAsync(host.Id, cancellationToken);
                    if (peer is {} device && !string.IsNullOrWhiteSpace(device.Offer.InstalledVersion) &&
                        device.Offer.ReleaseChannel is "stable" or "development")
                    {
                        hostChannels[host.Id] = device.Offer.ReleaseChannel;
                        directBaseUrls[host.Id] = device.Registration.Origin;
                        hostWebAccess[host.Id] = true;
                        return device.Offer.InstalledVersion;
                    }
                }
                catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
                { logger.LogDebug(ex, "Could not read installed version from the management connection for {HostId}", host.Id); }
            }
        }
        var access = await ui.CheckAsync(host, cancellationToken);
        if (access.Origin is not null)
        {
            hostWebAccess[host.Id] = access.Available;
            if (access.Available) directBaseUrls[host.Id] = access.Origin.ToString();
            webVersion = access.Version;
            if (access.Channel is "stable" or "development") { hostChannels[host.Id] = access.Channel; return webVersion; }
        }

        if (allowSshFallback && scopes is not null)
        {
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                var commands = scope.ServiceProvider.GetRequiredService<ICommandExecutionService>();
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timeout.CancelAfter(TimeSpan.FromSeconds(15));
                var result = await commands.ExecuteAsync(host, SavedReleaseMetadataCommand, cancellationToken: timeout.Token);
                if (result.IsSuccess)
                {
                    using var metadata = JsonDocument.Parse(result.StandardOutput.Trim());
                    var channel = ReadJsonString(metadata.RootElement, "releaseChannel");
                    if (channel is "stable" or "development") hostChannels[host.Id] = channel;
                    var version = ReadJsonString(metadata.RootElement, "version");
                    if (HasLinuxMadeSaneVersionShape(version)) return version!;
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
            catch (Exception ex) { logger.LogDebug(ex, "Saved LMS release metadata probe failed for {Host}.", host.Name); }
        }
        return webVersion;
    }

    private const string SavedReleaseMetadataScript = """
        import json,pathlib
        root=pathlib.Path('/var/lib/linuxmadesane/ce'); channel=None
        p=root/'update-channel.json'
        if p.exists():
         try:
          value=json.loads(p.read_text()).get('channel')
          if value in ('stable','development'): channel=value
         except (OSError,ValueError): pass
        if channel is None:
         p=pathlib.Path('/etc/linuxmadesane/ce/service.env')
         if p.exists():
          for line in p.read_text().splitlines():
           if line.startswith('ApplicationUpdates__Channel='):
            value=line.split('=',1)[1].strip().strip('"').strip("'")
            if value in ('stable','development'): channel=value
        version=None
        for name in ('/opt/linuxmadesane/ce/current/version.txt','/opt/linuxmadesane/ce/current/app/version.txt'):
         p=pathlib.Path(name)
         if p.exists():
          version=p.read_text().strip(); break
        print(json.dumps({'releaseChannel':channel,'version':version}))
        """;
    private static readonly string SavedReleaseMetadataCommand = BuildSavedReleaseMetadataCommand();
    private static string BuildSavedReleaseMetadataCommand()
    {
        var program = "python3 -c "+"\'" + SavedReleaseMetadataScript.Replace("\'", "\'\\\'\'") + "\'";
        return "if [ \"$(id -u)\" = 0 ]; then " + program + "; else sudo -n " + program + " 2>/dev/null || " + program + "; fi";
    }

    internal static string TryReadHealthVersion(string content)
    {
        if (string.IsNullOrWhiteSpace(content))
        {
            return string.Empty;
        }

        try
        {
            using var document = JsonDocument.Parse(content);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return string.Empty;
            var product = ReadJsonString(root, "product");
            var name = ReadJsonString(root, "name");
            var status = ReadJsonString(root, "status");
            var version = ReadJsonString(root, "version");
            var hasProductMarker =
                string.Equals(product, "linux-made-sane", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(name, "Linux Made Sane", StringComparison.OrdinalIgnoreCase);

            return hasProductMarker &&
                   string.Equals(status, "ok", StringComparison.OrdinalIgnoreCase) &&
                   HasLinuxMadeSaneVersionShape(version)
                ? version!.Trim()
                : string.Empty;
        }
        catch (JsonException)
        {
            return string.Empty;
        }
    }

    private static string? ReadJsonString(JsonElement root, string propertyName) =>
        root.TryGetProperty(propertyName, out var property) && property.ValueKind == JsonValueKind.String
            ? property.GetString()
            : null;

    private static bool HasLinuxMadeSaneVersionShape(string? version)
    {
        if (string.IsNullOrWhiteSpace(version))
        {
            return false;
        }

        var normalized = version.Trim();
        if (normalized.StartsWith('v') || normalized.StartsWith('V'))
        {
            normalized = normalized[1..];
        }

        var parts = normalized.Split('.', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return parts is { Length: 4 or 5 } && parts.All(static part => part.All(char.IsDigit));
    }

    private static string? FirstNonBlank(params string?[] values) =>
        values.Select(value => value?.Trim()).FirstOrDefault(value => !string.IsNullOrWhiteSpace(value));

    private static string BuildDirectWebUnavailableDetail() =>
        "SSH management may still work when direct HTTPS/HTTP access to the remote LMS is unavailable. Check the host’s LMS listening address and port.";

    private static string BuildLatestVersionUnavailableDetail(string installedVersion, string failure) =>
        string.IsNullOrWhiteSpace(failure)
            ? $"Installed version: {installedVersion}. Latest version check unavailable."
            : $"Installed version: {installedVersion}. Latest version check unavailable: {failure}";

    private static string SimplifyFailureMessage(Exception exception)
    {
        var message = exception.GetBaseException().Message.Trim();
        return string.IsNullOrWhiteSpace(message)
            ? exception.GetType().Name
            : message;
    }

    private static string NormalizeAbsoluteUrl(string? value, string fallback)
    {
        if (Uri.TryCreate(value?.Trim(), UriKind.Absolute, out var uri))
        {
            return uri.ToString();
        }

        return fallback;
    }

    private sealed record ReleaseManifestDto(
        string LatestVersion,
        string LatestCommunityVersion,
        string LatestProVersion)
    {
        public string? Channel { get; init; }
    }
}
