// Copyright (c) 2026 LMS Developer. All rights reserved.
// Applicable licence and release scope: see LICENSE.md for details.

// Copyright (c) 2026 LMS Developer. All rights reserved.
namespace LinuxMadeSane.Connect.Protocol.Models;

public sealed record ThreatIndicator(string Network, string Provider, string Category, int Confidence, long First, long Last, long Expires, string[] Cves, bool Enforce);
public sealed record ThreatFeedSnapshot(long Checked, long Success, string Health, string? ETag, DateTimeOffset? Modified, ThreatIndicator[] Indicators)
{
    public static ThreatFeedSnapshot Empty => new(0, 0, "Waiting for first refresh", null, null, []);
}

public sealed record ThreatFeedPage(string Revision, bool Reset, int Total, ThreatIndicator[] Rows, string[] Removed);

public static class ThreatFeedRevision
{
    public static string Calculate(IEnumerable<ThreatIndicator> rows)
    {
        using var hash = System.Security.Cryptography.IncrementalHash.CreateHash(System.Security.Cryptography.HashAlgorithmName.SHA256);
        foreach (var row in rows.OrderBy(i => i.Network, StringComparer.Ordinal))
            hash.AppendData(System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(row));
        return Convert.ToHexString(hash.GetHashAndReset());
    }

    public static bool ValidMirageRow(ThreatIndicator i, long now) => i is not null && i.Provider == "OffSeq Mirage" && i.Category == "Honeypot activity"
        && i.First > 0 && i.First <= i.Last && i.Last <= now + 300 && i.Expires == i.Last + 7 * 86400 && i.Confidence is >= 0 and <= 100 && (!i.Enforce || i.Confidence >= 85)
        && i.Cves is { Length: <= 32 } && i.Cves.All(c => c is { Length: <= 19 } && System.Text.RegularExpressions.Regex.IsMatch(c, @"^CVE-[0-9]{4}-[0-9]{4,10}$"));
}
