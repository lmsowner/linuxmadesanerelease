// Copyright (c) 2026 LMS Developer. All rights reserved.
// Applicable licence and release scope: see LICENSE.md for details.

// Copyright (c) 2026 LMS Developer. All rights reserved.
using System.Net;

namespace LinuxMadeSane.Connect.Protocol.Models;

// Observations are immutable UTC minutes. Replaying a batch cannot increment a count.
public sealed record DefenceSignal(string Kind, string Source, int Count)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public DefenceSshAttempt[]? Attempts {get;init;}
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public DefenceNetworkEvidence? Network { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? Account { get; init; }
    [System.Text.Json.Serialization.JsonIgnore]
    public string IncidentKind => Risk ?? Kind;
    // Older connectors understand the wire Kind and can ignore the optional risk evidence.
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? Risk { get; init; }
    public static IReadOnlyList<string> IncidentKinds { get; } = Array.AsReadOnly(new[] {
        "ssh-approval-required", "distributed-ssh", "ssh-failures", "sudo-denied", "unexpected-admin-login", "containment-declined",
        "world-writable-sshd", "world-writable-sudoers", "network-inbound", "network-inbound-exposed", "network-forwarded", "network-outbound", "network-outbound-high", "network-outbound-critical"
    });
    [System.Text.Json.Serialization.JsonIgnore]
    public bool NeedsReview => IncidentKinds.Contains(IncidentKind);
    [System.Text.Json.Serialization.JsonIgnore]
    public string Severity => IncidentKind switch { "network-outbound-critical" => "Critical", "network-outbound-high" or "network-inbound-exposed" or "ssh-approval-required" => "High", "network-outbound" or "network-forwarded" or "network-inbound" => "Warning", "distributed-ssh" => "High", "world-writable-sshd" or "world-writable-sudoers" => "Warning", "ssh-failures" or "sudo-denied" or "unexpected-admin-login" or "containment-declined" => "Warning", _ => "Information" };
    [System.Text.Json.Serialization.JsonIgnore]
    public string Description => IncidentKind switch
    {
        "network-inbound-exposed" => "Threat-listed source contacted a listener with a matching confirmed CVE",
        "network-inbound" => "Inbound contact from a threat-listed address",
        "network-forwarded" => "Forwarded contact involving a threat-listed address",
        "network-outbound" => "Outbound contact with a threat-listed address",
        "network-outbound-high" => "High-confidence outbound threat match",
        "network-outbound-critical" => "Possible compromise: critical outbound contact",
        "world-writable-sshd" => "Any local user could write to /etc/ssh/sshd_config",
        "world-writable-sudoers" => "Any local user could write to /etc/sudoers",
        "ssh-approval-required" => "Unrecognised SSH source blocked before authentication",
        "ssh-attempt" => "SSH authentication failure below local threshold",
        "ssh-failures" => "Repeated SSH authentication failures",
        "distributed-ssh" => "SSH failures from multiple addresses",
        "root-login" => "Successful root SSH login",
        "unexpected-admin-login" => "Privileged SSH login outside expected networks",
        "privileged-login" => "Successful privileged SSH login",
        "sudo-denied" => "Denied sudo authentication",
        "jail-ban" => "Fail2ban reported a ban",
        "jail-unban" => "Fail2ban reported a release",
        "containment-applied" => "LMS verified a containment action",
        "containment-released" => "LMS released containment",
        "containment-declined" => "LMS containment requires attention",
        "lockdown-confirmed" => "Lockdown confirmed for manual recovery",
        "privileged-account-change" => "Privileged Linux account or membership changed",
        "user-keys-change" => "User authorised key files changed",
        "lms-keys-change" => "Authorised keys changed during a recorded LMS account edit",
        "ssh-policy-change" => "SSH configuration changed",
        "sudo-policy-change" => "Sudo configuration changed",
        "ufw-change" => "UFW configuration changed",
        "managed-keys-change" => "LMS-managed authorised keys changed",
        "listener-change" => "Non-loopback listening ports changed",
        _ => "Unknown event"
    };
    // Older agents can still send routine successful logins. Keep those batches readable.
    [System.Text.Json.Serialization.JsonIgnore]
    public bool IsRoutineLogin => Kind is "root-login" or "privileged-login";
    [System.Text.Json.Serialization.JsonIgnore]
    public bool IsActionHistory => Kind is "jail-ban" or "jail-unban" or "containment-applied" or "containment-released" or "lockdown-confirmed";
    [System.Text.Json.Serialization.JsonIgnore]
    public bool IsCorrelationOnly => Kind == "ssh-attempt";
    public bool Valid() => !string.IsNullOrEmpty(Kind) && (Network == null || Network.Valid() && Network.Peer == Source && Kind==Network.IncidentKind) && (Risk == null || (Kind, Risk) is ("ssh-policy-change", "world-writable-sshd") or ("sudo-policy-change", "world-writable-sudoers")) && (Account==null || Kind is ("root-login" or "privileged-login" or "unexpected-admin-login") &&
        Account.Length is >0 and <=32 && Account.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-' or '.')) && Count is > 0 and <= 513 && (Kind switch
    {
        "world-writable-sshd" or "world-writable-sudoers" or "distributed-ssh" or "sudo-denied" or "ssh-policy-change" or "sudo-policy-change" or "ufw-change"
            or "managed-keys-change" or "listener-change" or "privileged-account-change" or "user-keys-change" or "lms-keys-change"
            or "containment-applied" or "containment-released" or "containment-declined" or "lockdown-confirmed" => Source == "",
        "network-inbound" or "network-inbound-exposed" or "network-forwarded" or "network-outbound" or "network-outbound-high" or "network-outbound-critical" or "ssh-approval-required" or "ssh-attempt" or "ssh-failures" or "root-login" or "privileged-login" or "unexpected-admin-login" or "jail-ban" or "jail-unban" =>
            Source is {Length: > 0 and <= 45} && !Source.Contains('%') && IPAddress.TryParse(Source, out var ip) && ip.ToString() == Source,
        _ => false
    });
}

public sealed record DefenceMinute(long Start, bool Limited, DefenceSignal[] Signals)
{
    public bool Valid(long now) => Start >= now - 31 * 86400 && Start <= now && Start % 60 == 0 &&
        Signals is {Length: <= 24} && Signals.All(s => s != null && s.Valid() && (s.Attempts==null || (s.Kind is "ssh-failures" or "ssh-attempt") && s.Attempts.Length<=8 &&
            s.Attempts.All(a=>a!=null && a.Valid(Start)) && s.Attempts.Sum(a=>a.Count)<=s.Count) && (!s.Kind.StartsWith("network-",StringComparison.Ordinal) || s.Network != null)) &&
        Signals.DistinctBy(s => (s.Kind,s.Source)).Count() == Signals.Length;
}
public sealed record DefenceTrafficCoverage(long At,string Health,string Inbound,string Outbound,string Forwarded,bool Hooks)
{
    public bool Valid(long now)=>At>=0 && At<=now+60 && Health is ("Monitoring" or "Passive sampling" or "Partial coverage" or "Disabled" or "No current indicators" or "Unavailable")
        && new[]{Inbound,Outbound,Forwarded}.All(mode=>mode is "Monitor" or "Disabled" or "Block");
}

public sealed record DefenceBatch(long ObservedThrough, string Health, DefenceMinute[] Minutes)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public DefenceTrafficCoverage? TrafficCoverage {get;init;}
    public bool SupportsSshJournalDetails {get;init;}
    public string Mode { get; init; } = "Monitor";
    public string[] BlockedSources { get; init; } = [];
    public bool LockdownActive { get; init; }
    public bool Valid(long after, long now) => (TrafficCoverage?.Valid(now) ?? true) && Mode is ("Monitor" or "Protect" or "Lockdown" or "Unknown") &&
        BlockedSources is { Length: <= 32 } && BlockedSources.All(s => new DefenceSignal("jail-ban", s, 1).Valid()) &&
        ObservedThrough >= 0 && ObservedThrough <= now + 5 &&
        Health is "Starting" or "Monitoring" or "Limited coverage" or "Journal unavailable" &&
        Minutes is {Length: <= 6} && Minutes.All(m => m != null && m.Valid(now) && m.Start > after && m.Start + 60 <= ObservedThrough) &&
        Minutes.Select(m => m.Start).SequenceEqual(Minutes.Select(m => m.Start).Distinct().Order());
}
