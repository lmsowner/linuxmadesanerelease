// Copyright (c) 2026 LMS Developer. See LICENSE.
using System.Globalization;
using System.IO.Compression;
using System.Text.RegularExpressions;
using LinuxMadeSane.Application.Contracts.Updates;
using LinuxMadeSane.Core.Models.Vulnerabilities;

namespace LinuxMadeSane.Web.Services;

internal sealed record PackageGuidance(string Patch, string Use, string Next, string Evidence,
    VulnerabilityRemediation? Fix = null)
{
    public bool Loaded { get; init; }
    public bool Covers(string id) => Fix is { CoveredByCandidate: > 0 } row &&
        (row.CoveredByCandidate == row.Findings || row.CoveredAdvisories.Contains(id));

    public static PackageGuidance Describe(VulnerabilityRemediation? row, PackageUsageSnapshot? snapshot,
        PackageUsageEvidence? usage, HostUpgradeablePackage? offer, bool checkedUpdates, bool expired)
    {
        bool loaded = usage is not null && (usage.Executables.Count + usage.Libraries.Count + usage.Listeners.Count > 0);
        var use = snapshot is null ? "Use wasn’t checked" : loaded ? "In use during the scan" :
            snapshot.ProcessCoverageComplete ? "No use seen during the scan" : "Only some programs were checked";
        var evidence = usage?.DeletedFiles == true
            ? "A program is still using a file that was replaced. Restart the affected program when it’s safe to do so." : "";
        PackageGuidance Result(string patch, string next, VulnerabilityRemediation? fix = null) =>
            new(patch, use, next, evidence, fix) { Loaded = loaded };
        if (row == null || !checkedUpdates)
            return Result("Updates need checking", "Open Packages, click Refresh, then run the scan again.");
        if (offer == null)
            return Result("No update offered", expired ?
                "Open Server Upgrades and check which supported version you can move to." :
                "There’s no newer version in Packages. Check the supplier’s advice and check for updates again later.");
        if (offer.CurrentVersion != row.InstalledVersion || offer.CandidateVersion != row.CandidateVersion)
            return Result("Package list changed", "The package list has changed. Run the scan again to see which updates will help.");
        if (row.CoveredByCandidate == 0)
            return Result("Update available",
                $"Version {offer.CandidateVersion} is available. We couldn’t confirm whether it fixes this problem.");
        return Result(row.CoveredByCandidate == row.Findings ? "Patch available" : "Partial fix available",
            $"Open Packages and review version {offer.CandidateVersion}. It should fix {row.CoveredByCandidate} of the {row.Findings} reported issues. Scan again after updating.", row);
    }
}

internal sealed record ReleaseSupport(DateOnly End, bool Extended)
{
    public static ReleaseSupport? Read(HostOsReleaseInfo os)
    {
        if (os.Id is not ("ubuntu" or "debian")) return null;
        try { return Parse(os, File.ReadLines($"/usr/share/distro-info/{os.Id}.csv").Take(256)); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
    }

    internal static ReleaseSupport? Parse(HostOsReleaseInfo os, IEnumerable<string> lines)
    {
        foreach (var line in lines)
        {
            var fields = line.Split(',');
            if (fields.Length < 6 || fields[2] != os.Codename || fields[0].Split(' ')[0] != os.VersionId) continue;
            if (DateOnly.TryParseExact(fields[5], "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var end))
                return new(end, os.Id == "debian" || fields[0].Contains("LTS", StringComparison.Ordinal));
        }
        return null;
    }
}

// Evidence is local to the expanded package. Never use a changelog match to suppress a finding.
internal static partial class PackageNotes
{
    [GeneratedRegex(@"^[a-z0-9][a-z0-9+.-]{0,127}\z")]
    private static partial Regex ValidName();
    [GeneratedRegex(@"\bCVE-[0-9]{4}-[0-9]{4,10}\b", RegexOptions.IgnoreCase)]
    private static partial Regex Advisory();

    internal static async Task<PackageCheck> CheckAsync(string package, CancellationToken token)
    {
        if (!ValidName().IsMatch(package)) return new(null, []);
        var installed = InstalledPackage.Read(package, token);
        if (installed?.Version == null) return new(installed, []);
        foreach (var filename in new[]{"changelog.Debian.gz","changelog.gz"})
        {
            try
            {
                using var file = File.OpenRead($"/usr/share/doc/{package}/{filename}");
                using var gzip = new GZipStream(file, CompressionMode.Decompress);
                using var reader = new StreamReader(gzip);
                var buffer = new char[65536];
                int count = await reader.ReadBlockAsync(buffer.AsMemory(), token);
                var notes = Parse(new string(buffer, 0, count), installed.Source, installed.SourceVersion);
                if (notes.Count > 0) return new(installed, notes);
            }
            catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException) { }
        }
        return new(installed, []);
    }

    internal static Dictionary<string,string> Parse(string text, string source, string version)
    {
        var notes = new Dictionary<string,string>(StringComparer.OrdinalIgnoreCase);
        using var lines = new StringReader(text);
        if (lines.ReadLine()?.StartsWith($"{source} ({version}) ", StringComparison.Ordinal) != true) return notes;
        string release = version;
        while (lines.ReadLine() is { } line && notes.Count < 512)
        {
            if (line.Length == 0) continue;
            if (char.IsAsciiLetterOrDigit(line[0]))
            {
                int end = line.IndexOf(") ", StringComparison.Ordinal);
                if (!line.StartsWith(source+" (",StringComparison.Ordinal) || end <= source.Length+2) break;
                release = line[(source.Length+2)..end];
                if (PackageVersion.Compare(release,version) is not (<= 0)) break;
                continue;
            }
            var bullet = line.TrimStart(' ', '*', '-', '+');
            foreach (Match match in Advisory().Matches(line))
            {
                var id = match.Value;
                var verb = bullet.StartsWith("Backport "+id,StringComparison.OrdinalIgnoreCase) ? "mention a fix added to an earlier version" :
                    bullet.StartsWith("Fix "+id,StringComparison.OrdinalIgnoreCase) ? "mention a fix" : "mention this issue";
                notes.TryAdd(id, $"The release notes for {release} {verb}.");
            }
        }
        return notes;
    }
}

internal sealed record PackageCheck(InstalledPackage? Installed, Dictionary<string,string> Notes)
{
    public string? Change(string scanned) => Installed switch
    {
        null => "LMS couldn’t check the installed version. Refresh Packages and scan again.",
        { Ambiguous: true } => "Several versions are installed. Check each version in Packages and scan again.",
        { Version: null } => "This package is no longer listed as installed. Scan again to update the results.",
        { Version: var v } when v != scanned => $"You now have {v}. Scan again to update the results.",
        _ => null
    };

    public (string Status, string Advice) Assess(VulnerabilityFinding finding, PackageGuidance guidance, string distribution)
    {
        if (Installed?.Version is not { } version) return ("Check again", Change(finding.InstalledVersion)!);
        bool changed = version != finding.InstalledVersion;
        var note = Notes.GetValueOrDefault(finding.Id);
        bool sameSupplier = distribution is "ubuntu" or "debian" &&
            string.Equals(distribution, finding.Source, StringComparison.OrdinalIgnoreCase);
        int? comparison = sameSupplier ? PackageVersion.Compare(Installed.SourceVersion, finding.FixedVersion) : null;
        if (comparison >= 0)
            return ("Meets the listed fix version",
                "The installed package is new enough to include this fix. Scan again to confirm." +
                (guidance.Evidence.Length > 0 ? " An older copy may still be running." : ""));
        string reason = note != null ? note + " We can’t confirm that the problem is fully fixed." :
            comparison < 0 ? "Your version is older than the listed fix." :
            "We couldn’t verify a fix for this version.";
        if (changed) return ("Version changed", reason + " Scan again before deciding what to update.");
        if (comparison < 0 && guidance.Covers(finding.Id) && guidance.Fix is { } offer &&
            PackageVersion.Compare(offer.CandidateVersion, finding.FixedVersion) >= 0)
            return ("Update available", reason + " Install the update in Packages, then scan again.");
        if (guidance.Fix != null)
            return ("Fix unconfirmed", reason + " Check the supplier’s advice before relying on the offered update.");
        return ("Fix unconfirmed", reason);
    }
}
