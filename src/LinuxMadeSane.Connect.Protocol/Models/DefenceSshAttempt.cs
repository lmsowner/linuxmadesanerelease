// Copyright (c) 2026 LMS Developer. All rights reserved.
// Applicable licence and release scope: see LICENSE.md for details.

// Copyright (c) 2026 LMS Developer. All rights reserved.
namespace LinuxMadeSane.Connect.Protocol.Models;

public sealed record DefenceSshAttempt(string? Username,string Method,bool InvalidUser,long First,long Last,int LastSourcePort,int Count)
{
    public static bool SafeName(string? name)=>name is {Length:>0 and <=64} && name.All(c=>char.IsAsciiLetterOrDigit(c) || c is '_' or '-' or '.' or '@' or '$' or '\\');
    public bool Valid(long minute)=> (Username==null || SafeName(Username)) && Method is ("password" or "publickey" or "keyboard-interactive" or "none" or "hostbased")
        && First>=minute && Last>=First && Last<minute+60 && LastSourcePort is >=1 and <=65535 && Count is >=1 and <=513;
}

public sealed record DefenceSshQuery(long Minute,string Source);

public sealed record SshProtectionRequest(string Kind, string Source, string Target, string? OperatorAddress)
{
    public bool Valid()
    {
        if (!new DefenceSignal("ssh-attempt", Source, 1).Valid() ||
            OperatorAddress != null && !new DefenceSignal("ssh-attempt", OperatorAddress, 1).Valid())
            return false;
        return Kind switch
        {
            "ip" or "gate" or "admit" => Target == Source,
            "range" => Target is {Length: <= 64} && Target.Contains('/') &&
                System.Net.IPNetwork.TryParse(Target, out var net) && net.PrefixLength > 0 &&
                net.ToString() == Target && net.Contains(System.Net.IPAddress.Parse(Source)),
            "country" => Target is {Length: 2} && Target.All(c => c is >= 'A' and <= 'Z') && Target != "ZZ",
            "region" => Target is "AF" or "AN" or "AS" or "EU" or "NA" or "OC" or "SA",
            _ => false
        };
    }
}
