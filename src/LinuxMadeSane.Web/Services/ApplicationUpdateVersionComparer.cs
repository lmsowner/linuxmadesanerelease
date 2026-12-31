// Copyright (c) 2026 LMS Developer. See LICENSE.md.
using System.Text.RegularExpressions;

namespace LinuxMadeSane.Web.Services;

public static class ApplicationUpdateVersionComparer
{
    private static readonly Regex DateVersion = new(@"\Av[0-9]{4}\.[0-9]{2}\.[0-9]{2}\.[0-9]{2}\.[0-9]{2}\z", RegexOptions.CultureInvariant);
    private static readonly Regex LegacyVersion = new(@"\A[0-9]{4}(\.[0-9]{1,9}){3,4}\z", RegexOptions.CultureInvariant);

    public static bool IsNewer(string? candidateVersion, string? currentVersion)
    {
        var candidate = Clean(candidateVersion);
        var current = Clean(currentVersion);
        if (!IsComparable(candidate) || !IsComparable(current)) return false;
        var left = candidate.Split('.').Select(long.Parse).ToArray();
        var right = current.Split('.').Select(long.Parse).ToArray();
        return left.AsSpan().SequenceCompareTo(right) > 0;
    }

    public static string BuildType(string version) =>
        IsDateVersion(version) || IsLegacy(Clean(version)) ? "Release" : "Development";

    public static bool IsDateVersion(string? version) =>
        version is { Length: > 0 and <= 96 } && DateVersion.IsMatch(version);

    public static bool IsRelease(string version, CeChannel channel) =>
        channel is CeChannel.Stable or CeChannel.Preview && IsDateVersion(version);

    public static string SourceTreeUrl(string version) =>
        "https://github.com/lmsowner/linuxmadesanerelease/tree/" +
        (version.StartsWith('v') || version.StartsWith('V') ? version : "v" + version);

    private static string Clean(string? version) => (version ?? "").Trim().TrimStart('v', 'V');
    private static bool IsLegacy(string version) => LegacyVersion.IsMatch(version);
    private static bool IsComparable(string version) => IsLegacy(version);
}
