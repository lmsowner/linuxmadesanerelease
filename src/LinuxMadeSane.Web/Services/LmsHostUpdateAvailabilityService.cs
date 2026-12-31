// Copyright (c) 2026 LMS Developer. All rights reserved.
// Applicable licence and release scope: see LICENSE.md for details.

using System.Text.Json;
using LinuxMadeSane.Core.Abstractions;
using LinuxMadeSane.Core.Models;
using LinuxMadeSane.Core.Models.Ai;
using LinuxMadeSane.Core.Versioning;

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
    public bool UpdateKeysMissing { get; init; }
    public bool UsesExistingUpdater { get; init; }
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
    public bool UpdateKeysMissing { get; init; }
    public bool HasVersion => !string.IsNullOrWhiteSpace(Version);
}

public sealed class LmsHostUpdateAvailabilityService(
    HttpClient httpClient,
    ILogger<LmsHostUpdateAvailabilityService> logger,
    ApplicationUpdateService? localUpdates = null,
    IServiceScopeFactory? scopes = null,
    LmsWebUiProbe? webProbe = null)
{
    private readonly System.Collections.Concurrent.ConcurrentDictionary<Guid, bool> existingUpdaters = new();
    private readonly System.Collections.Concurrent.ConcurrentDictionary<Guid, string> hostChannels = new();
    private readonly System.Collections.Concurrent.ConcurrentDictionary<Guid, bool> hostWebAccess = new();
    private readonly System.Collections.Concurrent.ConcurrentDictionary<Guid, string> directBaseUrls = new();
    public string? GetDirectBaseUrl(Guid hostId) => directBaseUrls.GetValueOrDefault(hostId);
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

        var preview = new Lazy<Task<LmsLatestVersionCheck>>(
            () => CheckLatestVersionAsync(cancellationToken, "preview"));
        var work = hosts
            .Where(ManagedHostCapabilities.IsLmsHost)
            .Select(host => CheckHostAsync(host, latestVersionCheck, cancellationToken, preview))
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
        var preview = new Lazy<Task<LmsLatestVersionCheck>>(() => CheckLatestVersionAsync(token, "preview"));
        return hosts.Select(CheckRow).ToList();

        async Task<LmsHostUpdateAvailability> CheckRow(ManagedHost host)
        {
            var key = host with { LastSeenUtc = null, LastConnectionTestStatus = default, OperatingStatus = default };
            try
            {
                return await cache.GetAsync("hosts", ("update", key), async () =>
                    await CheckHostAsync(host, await stable.Value, token, preview),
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
            return new LmsLatestVersionCheck(string.Empty, failure)
            {
                UpdateKeysMissing = ex is MissingReleaseKeysException
            };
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
        Lazy<Task<LmsLatestVersionCheck>>? preview = null) =>
        Task.Run(() => CheckHostCoreAsync(host, latestVersionCheck, cancellationToken, preview), cancellationToken);

    private async Task<LmsHostUpdateAvailability> CheckHostCoreAsync(
        ManagedHost host,
        LmsLatestVersionCheck latestVersionCheck,
        CancellationToken cancellationToken,
        Lazy<Task<LmsLatestVersionCheck>>? preview)
    {
        var installedVersion = AiLocalMachine.IsLocalMachine(host.Id)
            ? LinuxMadeSaneBuildVersion.GetCurrent(typeof(Program).Assembly)
            : await ProbeRemoteInstalledVersionAsync(host, cancellationToken, allowSshFallback: true);

        var channel = AiLocalMachine.IsLocalMachine(host.Id)
            ? localUpdates?.GetStatus().Channel ?? "stable"
            : hostChannels.GetValueOrDefault(host.Id, "stable");
        if (!AiLocalMachine.IsLocalMachine(host.Id) && existingUpdaters.GetValueOrDefault(host.Id))
            return new LmsHostUpdateAvailability(host.Id, LmsHostUpdateAvailabilityState.Unknown, installedVersion, "Unknown",
                "Use Update to check this server’s own release channel and install a newer build if available.")
            {
                ReleaseChannel = channel, UsesExistingUpdater = true, VerifiedDirectBaseUrl = GetDirectBaseUrl(host.Id),
                DirectWebReachable = hostWebAccess.GetValueOrDefault(host.Id)
            };
        if (channel == "preview")
            latestVersionCheck = await (preview?.Value ?? CheckLatestVersionAsync(cancellationToken, channel));
        return BuildAvailability(
            host.Id,
            installedVersion,
            latestVersionCheck.Version,
            latestVersionCheck.Failure) with { UpdateKeysMissing = latestVersionCheck.UpdateKeysMissing, VerifiedDirectBaseUrl = GetDirectBaseUrl(host.Id), ReleaseChannel = AiLocalMachine.IsLocalMachine(host.Id) ? channel : hostChannels.GetValueOrDefault(host.Id), DirectWebReachable = AiLocalMachine.IsLocalMachine(host.Id) || hostWebAccess.GetValueOrDefault(host.Id) };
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
        using var requestCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        requestCts.CancelAfter(ManifestTimeout);
        if (localUpdates is null) throw new InvalidOperationException("Signed CE updates unavailable.");
        return (await localUpdates.GetReleaseAsync(channel == "preview" ? CeChannel.Preview : CeChannel.Stable, requestCts.Token)).Version;
    }

    private async Task<string> ProbeRemoteInstalledVersionAsync(
        ManagedHost host,
        CancellationToken cancellationToken, bool allowSshFallback = false)
    {
        var webVersion = string.Empty;
        hostWebAccess[host.Id] = false;
        hostChannels.TryRemove(host.Id, out _);
        existingUpdaters.TryRemove(host.Id, out _);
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
                        device.Offer.ReleaseChannel is "stable" or "preview" && HasLinuxMadeSaneVersionShape(device.Offer.InstalledVersion))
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
            if (access.UsesExistingUpdater && access.Channel != null)
            {
                hostChannels[host.Id] = access.Channel;
                existingUpdaters[host.Id] = true;
                return webVersion;
            }
            if (access.Channel is "stable" or "preview") { hostChannels[host.Id] = access.Channel; return webVersion; }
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
                    if (channel is "stable" or "preview" or "development") hostChannels[host.Id] = channel;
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
          state=json.loads(p.read_text())
          if state.get('channel')=='development': channel='development'
          elif state.get('channel')=='stable': channel='stable'
          elif state.get('channel')=='preview' and state.get('previewConfirmed') is True: channel='preview'
         except (OSError,ValueError): pass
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
        if (ApplicationUpdateVersionComparer.IsDateVersion(normalized) ||
            ApplicationUpdateVersionComparer.BuildType(normalized) is "Stable" or "Preview" or "Release") return true;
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

}
