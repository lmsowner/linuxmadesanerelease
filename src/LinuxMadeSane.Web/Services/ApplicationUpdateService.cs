// Copyright (c) 2026 LMS Developer. All rights reserved.
// Applicable licence and release scope: see LICENSE.md for details.

using Notice = LinuxMadeSane.Infrastructure.Services.Notifications.Activity;
using NotificationEvents = LinuxMadeSane.Infrastructure.Services.Notifications.NotificationEvents;
using System.Diagnostics;
using LinuxMadeSane.Core.Abstractions;
using System.Text.Json;
using LinuxMadeSane.Core.Versioning;
using Microsoft.Extensions.Options;

namespace LinuxMadeSane.Web.Services;

public sealed class ApplicationUpdateService(
    HttpClient httpClient,
    IOptionsMonitor<ApplicationUpdateOptions> optionsMonitor,
    ILogger<ApplicationUpdateService> logger,
    ApplicationReleaseChannel? channelStore = null,
    NotificationEvents? notices = null)
{
    private const int MaxLogLines = 180;
    internal string KeyRoot { get; init; } = "/etc/linuxmadesane/release-keys";
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private readonly SemaphoreSlim operationLock = new(1, 1);
    private readonly object syncRoot = new();
    private CeChannel selection = channelStore?.Read() ?? CeChannel.Stable;
    private string releaseChannel => ApplicationReleaseChannel.Name(selection);
    // The separately licensed connector has its own existing release configuration.
    internal string ConnectorChannel => optionsMonitor.CurrentValue.Channel == "development" ? "development" : "stable";
    private ApplicationUpdateStatus status = BuildInitialStatus(optionsMonitor.CurrentValue);

    public ApplicationUpdateStatus GetStatus()
    {
        lock (syncRoot)
        {
            return status with
            {
                LogLines = status.LogLines.ToArray(), Channel = releaseChannel,
                ManifestUrl = status.Edition == "community" ? SignedCeRelease.Url(selection) : status.ManifestUrl
            };
        }
    }

    public async Task<ApplicationUpdateStatus> SelectChannelAsync(CeChannel channel, bool previewConfirmed, IHostAdministrationContext actor, CancellationToken cancellationToken = default)
    {
        if (await actor.GetAdministratorIdAsync(cancellationToken) is null)
            throw new UnauthorizedAccessException("Administrator access is required to change the update channel.");
        if (channelStore is null || NormalizeEdition(optionsMonitor.CurrentValue.Edition) != "community")
            throw new InvalidOperationException("CE channel settings are unavailable.");
        if (!await operationLock.WaitAsync(0, cancellationToken)) throw new InvalidOperationException("Wait for the current update operation to finish.");
        try
        {
            await channelStore.SaveAsync(channel, previewConfirmed, cancellationToken);
            lock (syncRoot)
            {
                selection = channel;
                status = BuildInitialStatus(optionsMonitor.CurrentValue) with { ManifestUrl = SignedCeRelease.Url(channel) };
            }
            return GetStatus();
        }
        finally { operationLock.Release(); }
    }

    public async Task<ApplicationUpdateStatus> CheckForUpdatesAsync(CancellationToken cancellationToken = default)
    {
        if (!await operationLock.WaitAsync(0, cancellationToken))
        {
            return GetStatus();
        }

        try
        {
            return await CheckForUpdatesCoreAsync(cancellationToken);
        }
        finally
        {
            operationLock.Release();
        }
    }

    public bool AllowsManagedInstallation => optionsMonitor.CurrentValue.AllowManagedInstallation;

    private ApplicationUpdateStatus ConsoleOnly() => GetStatus() with
    {
        State = ApplicationUpdateState.Failed,
        Summary = "Managed installation is disabled by this host.",
        Detail = "Use the local administrator console to update Linux Made Sane.",
        ProgressPercent = 0
    };

    public async Task<ApplicationUpdateStatus> InstallLatestAsync(CancellationToken cancellationToken = default,
        IHostAdministrationContext? actor = null, ApplicationUpdateStatus? scheduled = null)
    {
        if (!AllowsManagedInstallation) return ConsoleOnly();
        if (!await operationLock.WaitAsync(0, cancellationToken))
        {
            return GetStatus();
        }

        try
        {
            var options = optionsMonitor.CurrentValue;
            if (scheduled is not null && (!options.Enabled || !options.InstallAutomatically ||
                scheduled.Channel != releaseChannel || !GetStatus().IsUpdateAvailable)) return GetStatus();
            if (actor is not null && await actor.GetAdministratorIdAsync(cancellationToken) is null)
                return ConsoleOnly() with { Summary = "Administrator access is required to install updates." };
            var edition = NormalizeEdition(options.Edition);
            if (!edition.Equals("community", StringComparison.OrdinalIgnoreCase) &&
                string.IsNullOrWhiteSpace(options.UpdateCommand))
            {
                SetStatus(current => current with
                {
                    State = ApplicationUpdateState.Failed,
                    Summary = "Protected updates need a configured update command.",
                    Detail = "The built-in public installer is for Community Edition. Configure ApplicationUpdates:UpdateCommand before enabling Pro or Enterprise self-update.",
                    ProgressPercent = 0
                });
                AppendLog("Update install refused because this edition does not have a protected update command configured.");
                return GetStatus();
            }

            var check = await CheckForUpdatesCoreAsync(cancellationToken);
            if (!check.IsUpdateAvailable ||
                scheduled is not null && (scheduled.LatestVersion != check.LatestVersion ||
                    scheduled.AvailableChannel != check.AvailableChannel || !optionsMonitor.CurrentValue.InstallAutomatically))
                return check;
            if (actor is not null && await actor.GetAdministratorIdAsync(cancellationToken) is null)
                return ConsoleOnly() with { Summary = "Administrator access is required to install updates." };

            var startedAtUtc = DateTimeOffset.UtcNow;
            SetStatus(current => current with
            {
                State = ApplicationUpdateState.Installing,
                Summary = $"Installing Linux Made Sane {current.LatestVersion}.",
                Detail = "The updater is downloading the latest public release and applying it in place.",
                ProgressPercent = 5,
                LastInstallStartedAtUtc = startedAtUtc,
                LastInstallCompletedAtUtc = null
            });
            AppendLog($"Starting self-update from {check.CurrentVersion} to {check.LatestVersion}.");

            // Policy can change while the release manifest is being fetched.
            if (!AllowsManagedInstallation)
            {
                var denied = ConsoleOnly();
                SetStatus(_ => denied);
                return denied;
            }
            var updateCommand = BuildUpdateCommand(options);
            AppendLog(edition == "community"
                ? updateCommand.RunsDetached
                    ? "Handing the update to the detached systemd self-update helper."
                    : "Running the installed update helper or public Community installer."
                : "Running the configured update command.");
            var exitCode = await RunUpdateCommandAsync(updateCommand, options, cancellationToken);
            var completedAtUtc = DateTimeOffset.UtcNow;

            if (exitCode == 0)
            {
                if (updateCommand.RunsDetached)
                {
                    SetStatus(current => current with
                    {
                        State = ApplicationUpdateState.Installing,
                        Summary = $"Linux Made Sane {current.LatestVersion} update started.",
                        Detail = "The update is running outside the LMS web process. The service will restart when the installer reaches the service phase.",
                        ProgressPercent = Math.Max(current.ProgressPercent, 20),
                        LastInstallCompletedAtUtc = null
                    });
                    AppendLog("Detached self-update was queued successfully. LMS should restart during the install.");
                    return GetStatus();
                }

                SetStatus(current => current with
                {
                    State = ApplicationUpdateState.Completed,
                    Summary = $"Linux Made Sane {current.LatestVersion} installed.",
                    Detail = "The service may restart as part of the installer. Refresh the UI if the connection drops during the update.",
                    ProgressPercent = 100,
                    IsUpdateAvailable = false,
                    LastInstallCompletedAtUtc = completedAtUtc
                });
                AppendLog("Self-update completed successfully.");
            }
            else
            {
                SetStatus(current => current with
                {
                    State = ApplicationUpdateState.Failed,
                    Summary = $"Update failed with exit code {exitCode}.",
                    Detail = "Review the updater log. The existing service remains in place unless the installer reached its restart phase.",
                    ProgressPercent = Math.Max(current.ProgressPercent, 95),
                    LastInstallCompletedAtUtc = completedAtUtc
                });
                AppendLog($"Self-update failed with exit code {exitCode}.");
            }

            return GetStatus();
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            SetStatus(current => current with
            {
                State = ApplicationUpdateState.Failed,
                Summary = "Update cancelled.",
                Detail = "The update operation was cancelled before it completed."
            });
            throw;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Linux Made Sane self-update failed.");
            SetStatus(current => current with
            {
                State = ApplicationUpdateState.Failed,
                Summary = "Update failed.",
                Detail = ex.Message,
                ProgressPercent = Math.Max(current.ProgressPercent, 95),
                LastInstallCompletedAtUtc = DateTimeOffset.UtcNow
            });
            AppendLog($"Update failed: {ex.Message}");
            return GetStatus();
        }
        finally
        {
            operationLock.Release();
        }
    }

    private async Task<ApplicationUpdateStatus> CheckForUpdatesCoreAsync(CancellationToken cancellationToken)
    {
        var options = optionsMonitor.CurrentValue;
        var edition = NormalizeEdition(options.Edition);
        var manifestUrl = edition == "community" ? SignedCeRelease.Url(selection) :
            NormalizeAbsoluteUrl(options.ManifestUrl, "https://www.linuxmadesane.com/api/downloads/manifest");
        var installScriptUrl = NormalizeAbsoluteUrl(options.InstallScriptUrl, "https://www.linuxmadesane.com/install.sh");
        var rid = edition == "community" ? SignedCeRelease.Rid : NormalizeRid(options.Rid);
        var currentVersion = LinuxMadeSaneBuildVersion.GetCurrent(typeof(Program).Assembly);

        SetStatus(current => current with
        {
            State = ApplicationUpdateState.Checking,
            IsUpdateAvailable = false, LatestVersion = "unknown", AvailableChannel = null,
            PublishedUtc = null, DownloadSize = null, ReleaseNotes = null, SourceUrl = null,
            Summary = "Checking for Linux Made Sane updates.",
            Detail = manifestUrl,
            CurrentVersion = currentVersion,
            Edition = edition,
            Rid = rid,
            ManifestUrl = manifestUrl,
            InstallScriptUrl = installScriptUrl,
            ScheduledChecksEnabled = options.Enabled,
            InstallAutomatically = options.InstallAutomatically,
            CheckIntervalMinutes = NormalizeIntervalMinutes(options.CheckIntervalMinutes),
            ProgressPercent = 15
        });
        AppendLog($"Checking release manifest: {manifestUrl}");

        try
        {
            if (edition == "community")
            {
                var release = await GetReleaseAsync(selection, cancellationToken);
                var asset = release.ForRuntime(rid);
                var available = release.CanUpgrade(currentVersion);
                var ahead = ApplicationUpdateVersionComparer.IsNewer(currentVersion, release.Version);
                SetStatus(current => current with
                {
                    State = available ? ApplicationUpdateState.UpdateAvailable : ApplicationUpdateState.UpToDate,
                    Summary = available ? $"Linux Made Sane {release.Version} is available." :
                        ahead ? $"Your installed version is ahead of {release.Channel}." :
                        release.Version == currentVersion ? $"Linux Made Sane is current at {currentVersion}." :
                        "This update cannot be installed directly.",
                    Detail = ahead ? $"Keep this version until {release.Channel} catches up. No downgrade will be installed." :
                        available || release.Version == currentVersion ? $"{release.Channel} · {FormatBytes(asset.Size)}" :
                        $"Requires version {release.MinimumUpgradeVersion} or later. Check the upgrade instructions.",
                    LatestVersion = release.Version, AvailableChannel = release.Channel, IsUpdateAvailable = available,
                    PublishedUtc = release.PublishedUtc, ReleaseNotes = release.ReleaseNotes, SourceUrl = release.SourceUrl,
                    DownloadSize = FormatBytes(asset.Size), LastCheckedAtUtc = DateTimeOffset.UtcNow, ProgressPercent = 100
                });
                AppendLog($"Verified {release.Channel} {release.Version} for {rid}.");
                return GetStatus();
            }
            using var response = await httpClient.GetAsync(manifestUrl, cancellationToken);
            response.EnsureSuccessStatusCode();
            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
            var manifest = await JsonSerializer.DeserializeAsync<ReleaseManifestDto>(stream, JsonOptions, cancellationToken);
            if (manifest is null)
            {
                throw new InvalidOperationException("The release manifest was empty.");
            }

            if (manifest.Channel is not null && manifest.Channel != releaseChannel)
                throw new InvalidOperationException("The release server returned a different update channel. Try the update check again.");
            var latestVersion = ResolveLatestVersion(manifest, edition);
            var matchingAsset = ResolveMatchingAsset(manifest, edition, latestVersion, rid);
            var isAvailable = matchingAsset is not null && ApplicationUpdateVersionComparer.IsNewer(latestVersion, currentVersion);
            var checkedAtUtc = DateTimeOffset.UtcNow;

            SetStatus(current => current with
            {
                State = isAvailable ? ApplicationUpdateState.UpdateAvailable : ApplicationUpdateState.UpToDate,
                Summary = string.IsNullOrWhiteSpace(latestVersion) ? $"No {releaseChannel} CE release has been approved yet." : isAvailable
                    ? $"Linux Made Sane {latestVersion} is available."
                    : $"Linux Made Sane is current at {currentVersion}.",
                Detail = string.IsNullOrWhiteSpace(latestVersion) ? "Your installed LMS remains unchanged." : matchingAsset is null
                    ? $"No {edition} {rid} tarball is listed in the release manifest yet."
                    : $"{matchingAsset.FileName} · {FormatBytes(matchingAsset.SizeBytes)} · sha256 {matchingAsset.Sha256}",
                CurrentVersion = currentVersion,
                LatestVersion = latestVersion,
                IsUpdateAvailable = isAvailable && matchingAsset is not null,
                LastCheckedAtUtc = checkedAtUtc,
                ProgressPercent = 100
            });

            AppendLog(matchingAsset is null
                ? $"Manifest checked. Latest {edition} version is {latestVersion}, but no {rid} asset was found."
                : $"Manifest checked. Latest {edition} {rid} asset is {matchingAsset.FileName}.");
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Linux Made Sane update check timed out.");
            SetStatus(current => current with
            {
                State = ApplicationUpdateState.Failed,
                Summary = "Update check timed out.",
                Detail = "The release manifest did not respond in time. Check the network connection and try again.",
                IsUpdateAvailable = false,
                ProgressPercent = 100
            });
            AppendLog("Update check timed out while reading the release manifest.");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Linux Made Sane update check failed.");
            SetStatus(current => current with
            {
                State = ApplicationUpdateState.Failed,
                Summary = "Update check failed.",
                Detail = ex.Message,
                IsUpdateAvailable = false,
                ProgressPercent = 100
            });
            AppendLog($"Update check failed: {ex.Message}");
        }

        return GetStatus();
    }

    private async Task<int> RunUpdateCommandAsync(
        ApplicationUpdateCommand command,
        ApplicationUpdateOptions options,
        CancellationToken cancellationToken)
    {
        using var timeoutCancellationTokenSource = new CancellationTokenSource(
            TimeSpan.FromMinutes(Math.Clamp(options.InstallTimeoutMinutes, 5, 180)));
        using var linkedCancellationTokenSource = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken,
            timeoutCancellationTokenSource.Token);
        var linkedToken = linkedCancellationTokenSource.Token;

        using var process = new Process();
        process.StartInfo = new ProcessStartInfo
        {
            FileName = "bash",
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        if (command.RunsDetached)
        {
            process.StartInfo.FileName = "/usr/bin/sudo";
            process.StartInfo.ArgumentList.Add("-n");
            process.StartInfo.ArgumentList.Add(command.ShellCommand);
            process.StartInfo.ArgumentList.Add(GetStatus().AvailableChannel!);
            process.StartInfo.ArgumentList.Add(GetStatus().LatestVersion);
        }
        else
        {
            process.StartInfo.ArgumentList.Add("-lc");
            process.StartInfo.ArgumentList.Add(command.ShellCommand);
        }
        process.OutputDataReceived += (_, args) => HandleProcessOutput(args.Data, false);
        process.ErrorDataReceived += (_, args) => HandleProcessOutput(args.Data, true);

        if (!process.Start())
        {
            throw new InvalidOperationException("The updater process did not start.");
        }

        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        try
        {
            await process.WaitForExitAsync(linkedToken);
            return process.ExitCode;
        }
        catch (OperationCanceledException) when (timeoutCancellationTokenSource.IsCancellationRequested &&
                                                !cancellationToken.IsCancellationRequested)
        {
            TryKillProcessTree(process);
            AppendLog("Updater timed out and was stopped.");
            return 124;
        }
        catch (OperationCanceledException)
        {
            TryKillProcessTree(process);
            throw;
        }
    }

    private static void TryKillProcessTree(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch
        {
        }
    }

    private void HandleProcessOutput(string? line, bool isError)
    {
        if (string.IsNullOrWhiteSpace(line))
        {
            return;
        }

        var trimmed = line.TrimEnd();
        AppendLog(isError ? $"stderr: {trimmed}" : trimmed);
        var progress = EstimateInstallProgress(trimmed);
        if (progress.HasValue)
        {
            SetStatus(current => current with
            {
                ProgressPercent = Math.Max(current.ProgressPercent, progress.Value),
                Detail = trimmed
            });
        }
    }

    private static int? EstimateInstallProgress(string line)
    {
        if (line.Contains("Downloading", StringComparison.OrdinalIgnoreCase))
        {
            return 25;
        }

        if (line.Contains("unpack", StringComparison.OrdinalIgnoreCase))
        {
            return 45;
        }

        if (line.Contains("install", StringComparison.OrdinalIgnoreCase))
        {
            return 65;
        }

        if (line.Contains("Starting", StringComparison.OrdinalIgnoreCase) ||
            line.Contains("restart", StringComparison.OrdinalIgnoreCase))
        {
            return 85;
        }

        if (line.Contains("complete", StringComparison.OrdinalIgnoreCase) ||
            line.Contains("installed", StringComparison.OrdinalIgnoreCase))
        {
            return 98;
        }

        return null;
    }

    internal async Task<SignedCeRelease> GetReleaseAsync(CeChannel selected, CancellationToken token)
    {
        if (channelStore is null) throw new InvalidOperationException("Update settings unavailable.");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        if (selected == CeChannel.Stable)
            return await SignedCeRelease.FetchAsync(httpClient, CeChannel.Stable, channelStore, timeout.Token, KeyRoot);

        SignedCeRelease? preview = null;
        try { preview = await SignedCeRelease.FetchAsync(httpClient, CeChannel.Preview, channelStore, timeout.Token, KeyRoot); }
        catch (HttpRequestException ex) when (ex.StatusCode == System.Net.HttpStatusCode.NotFound) { }
        try
        {
            var stable = await SignedCeRelease.FetchAsync(httpClient, CeChannel.Stable, channelStore, timeout.Token, KeyRoot);
            return preview is null || ApplicationUpdateVersionComparer.IsNewer(stable.Version, preview.Version) ? stable : preview;
        }
        catch (HttpRequestException ex) when (preview != null && ex.StatusCode == System.Net.HttpStatusCode.NotFound) { return preview; }
    }

    private static ApplicationUpdateCommand BuildUpdateCommand(ApplicationUpdateOptions options)
    {
        if (NormalizeEdition(options.Edition) != "community")
            return new ApplicationUpdateCommand(options.UpdateCommand.Trim(), false);
        const string helper = "/usr/local/sbin/lms-ce-update";
        if (!OperatingSystem.IsLinux() || !File.Exists(helper))
            throw new InvalidOperationException("Install the signed CE update helper from the administrator console first.");
        return new ApplicationUpdateCommand(helper, true);
    }

    private string? announcedVersion;

    private void SetStatus(Func<ApplicationUpdateStatus, ApplicationUpdateStatus> update)
    {
        lock (syncRoot)
        {
            var previous = status.State;
            status = update(status);
            if (status.State == ApplicationUpdateState.UpdateAvailable && status.IsUpdateAvailable && status.LatestVersion != announcedVersion)
            {
                announcedVersion = status.LatestVersion;
                notices?.Count(Notice.UpdateAvailable);
            }
            if (status.State == ApplicationUpdateState.Failed && previous != ApplicationUpdateState.Failed)
                notices?.Count(Notice.UpdateFailed);
        }
    }

    private void AppendLog(string message)
    {
        lock (syncRoot)
        {
            var line = $"[{DateTimeOffset.Now:HH:mm:ss}] {message}";
            status = status with
            {
                LogLines = status.LogLines
                    .Append(line)
                    .TakeLast(MaxLogLines)
                    .ToArray()
            };
        }
    }

    private static ApplicationUpdateStatus BuildInitialStatus(ApplicationUpdateOptions options)
    {
        var currentVersion = LinuxMadeSaneBuildVersion.GetCurrent(typeof(Program).Assembly);
        return new ApplicationUpdateStatus(
            ApplicationUpdateState.Idle,
            "Update status has not been checked yet.",
            "Run a manual check or wait for the scheduled update check.",
            currentVersion,
            "unknown",
            false,
            NormalizeEdition(options.Edition),
            NormalizeEdition(options.Edition) == "community" ? SignedCeRelease.Rid : NormalizeRid(options.Rid),
            NormalizeEdition(options.Edition) == "community" ? SignedCeRelease.Url(CeChannel.Stable) : NormalizeAbsoluteUrl(options.ManifestUrl, "https://www.linuxmadesane.com/api/downloads/manifest"),
            NormalizeAbsoluteUrl(options.InstallScriptUrl, "https://www.linuxmadesane.com/install.sh"),
            options.Enabled,
            options.InstallAutomatically,
            NormalizeIntervalMinutes(options.CheckIntervalMinutes),
            0,
            null,
            null,
            null,
            []);
    }

    private static string ResolveLatestVersion(ReleaseManifestDto manifest, string edition)
    {
        var latest = edition.Equals("pro", StringComparison.OrdinalIgnoreCase)
            ? manifest.LatestProVersion
            : manifest.LatestCommunityVersion;

        return !string.IsNullOrWhiteSpace(manifest.Channel) ? (latest ?? "").Trim() : string.IsNullOrWhiteSpace(latest) ? manifest.LatestVersion : latest.Trim();
    }

    private static ReleaseAssetDto? ResolveMatchingAsset(
        ReleaseManifestDto manifest,
        string edition,
        string latestVersion,
        string rid)
    {
        var releases = edition.Equals("pro", StringComparison.OrdinalIgnoreCase)
            ? manifest.Pro
            : manifest.Community;

        return releases
            .Where(asset => asset.Version.Equals(latestVersion, StringComparison.OrdinalIgnoreCase))
            .Where(asset => asset.Rid.Equals(rid, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(asset => asset.PublishedAtUtc)
            .FirstOrDefault();
    }

    private static string NormalizeEdition(string? edition) =>
        string.Equals(edition?.Trim(), "pro", StringComparison.OrdinalIgnoreCase)
            ? "pro"
            : "community";

    private static string NormalizeRid(string? rid) =>
        string.IsNullOrWhiteSpace(rid) ? "linux-x64" : rid.Trim();

    private static string NormalizeAbsoluteUrl(string? value, string fallback)
    {
        if (Uri.TryCreate(value?.Trim(), UriKind.Absolute, out var uri))
        {
            return uri.ToString();
        }

        return fallback;
    }

    private static int NormalizeIntervalMinutes(int value) => Math.Clamp(value, 15, 10_080);

    private sealed record ApplicationUpdateCommand(string ShellCommand, bool RunsDetached);

    private static string FormatBytes(long bytes)
    {
        string[] units = ["B", "KB", "MB", "GB", "TB"];
        var value = (double)Math.Max(bytes, 0);
        var unit = 0;
        while (value >= 1024 && unit < units.Length - 1)
        {
            value /= 1024;
            unit++;
        }

        return unit == 0 ? $"{value:0} {units[unit]}" : $"{value:0.#} {units[unit]}";
    }

    private sealed record ReleaseManifestDto(
        string LatestVersion,
        string LatestCommunityVersion,
        string LatestProVersion,
        IReadOnlyList<ReleaseAssetDto> Community,
        IReadOnlyList<ReleaseAssetDto> Pro)
    { public string? Channel { get; init; } }

    private sealed record ReleaseAssetDto(
        string Edition,
        string Version,
        string Rid,
        string FileName,
        long SizeBytes,
        string Sha256,
        DateTimeOffset PublishedAtUtc);
}
