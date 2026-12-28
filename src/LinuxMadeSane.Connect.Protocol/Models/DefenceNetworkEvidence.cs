// Copyright (c) 2026 LMS Developer. All rights reserved.
// Applicable licence and release scope: see LICENSE.md for details.

// Copyright (c) 2026 LMS Developer. All rights reserved.
using System.Net;
using System.Text.RegularExpressions;

namespace LinuxMadeSane.Connect.Protocol.Models;

public sealed record DefenceNetworkEvidence(string Direction, string Source, string Destination, int SourcePort, int DestinationPort,
    string Protocol, string Action, string State, string Peer, int Count)
{
    [System.Text.Json.Serialization.JsonIgnore]
    public string IncidentKind => Direction switch { "Inbound" when ExposedCves.Length>0 => "network-inbound-exposed", "Inbound" => "network-inbound", "Forwarded" => "network-forwarded", _ when Severity == "Critical" => "network-outbound-critical", _ when Severity == "High" => "network-outbound-high", _ => "network-outbound" };
    public string[] ExposedCves { get; init; } = [];
    public bool Persistent { get; init; }
    public string Severity => Direction != "Outbound" ? (Direction=="Inbound" && ExposedCves.Length>0 ? "High" : "Warning") : Confidence >= 85 && (Persistent || State == "established" && Category == "Command and control" || Category == "Malware" && (Pid != null || Container != null) || Action == "blocked" && Count >= 5) ? "Critical" : Confidence >= 80 ? "High" : "Warning";
    public int? Pid { get; init; }
    public int? Uid { get; init; }
    public string? Executable { get; init; }
    public string? Service { get; init; }
    public string? Container { get; init; }
    public string Category { get; init; } = "";
    public string Attribution { get; init; } = "";
    public string[] Cves { get; init; } = [];
    public int Confidence { get; init; }
    public bool Valid() => Direction is "Inbound" or "Outbound" or "Forwarded" && Ip(Source) && Ip(Destination)
        && (Direction == "Inbound" ? Peer == Source : Direction == "Outbound" ? Peer == Destination : Peer == Source || Peer == Destination)
        && SourcePort is >= 0 and <= 65535 && DestinationPort is >= 0 and <= 65535 && Count is >= 1 and <= 513
        && Protocol is "tcp" or "udp" or "icmp" or "icmpv6" or "ipv6-icmp"
        && Action is "observed" or "permitted" or "blocked" or "excepted" && State is "attempted" or "established"
        && Confidence is >= 0 and <= 100 && Category is "Honeypot activity" or "Command and control" or "Malware" or "Cryptomining" or "Malicious endpoint"
        && Attribution is { Length: > 0 and <= 100 } && Attribution.All(c => char.IsAsciiLetterOrDigit(c) || c is ' ' or '-' or ',')
        && Safe(Executable, 240) && Safe(Service, 100) && Safe(Container, 64) && Pid is null or > 0 && Uid is null or >= 0
        && ExposedCves is {Length:<=32} && Cves is { Length: <= 32 } && ExposedCves.All(c=>Cves.Contains(c)) && Cves.All(c => c is { Length: <= 19 } && Regex.IsMatch(c, @"^CVE-[0-9]{4}-[0-9]{4,10}$"));
    private static bool Ip(string? s) => s is { Length: > 0 and <= 45 } && !s.Contains('%') && IPAddress.TryParse(s, out var ip) && ip.ToString() == s;
    private static bool Safe(string? s, int length) => s == null || s.Length <= length && !s.Any(char.IsControl);
}
