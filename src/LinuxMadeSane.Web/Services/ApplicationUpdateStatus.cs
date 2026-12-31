// Copyright (c) 2026 LMS Developer. All rights reserved.
// Applicable licence and release scope: see LICENSE.md for details.

namespace LinuxMadeSane.Web.Services;

public enum ApplicationUpdateState
{
    Idle,
    Checking,
    UpToDate,
    UpdateAvailable,
    Installing,
    Completed,
    Failed
}

public sealed record ApplicationUpdateStatus(
    ApplicationUpdateState State,
    string Summary,
    string Detail,
    string CurrentVersion,
    string LatestVersion,
    bool IsUpdateAvailable,
    string Edition,
    string Rid,
    string ManifestUrl,
    string InstallScriptUrl,
    bool ScheduledChecksEnabled,
    bool InstallAutomatically,
    int CheckIntervalMinutes,
    int ProgressPercent,
    DateTimeOffset? LastCheckedAtUtc,
    DateTimeOffset? LastInstallStartedAtUtc,
    DateTimeOffset? LastInstallCompletedAtUtc,
    IReadOnlyList<string> LogLines)
{
    public string BuildType => ApplicationUpdateVersionComparer.IsDateVersion(CurrentVersion)
        ? (Channel == "preview" ? "Preview" : "Stable")
        : ApplicationUpdateVersionComparer.BuildType(CurrentVersion);
    public string? AvailableChannel { get; init; }
    public string? DownloadSize { get; init; }
    public string? ReleaseNotes { get; init; }
    public string? SourceUrl { get; init; }
    public DateTimeOffset? PublishedUtc { get; init; }
    public string Channel { get; init; } = "stable";
}
