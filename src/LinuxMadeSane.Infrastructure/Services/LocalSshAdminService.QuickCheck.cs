// Copyright (c) 2026 LMS Developer. All rights reserved.
// Applicable licence and release scope: see LICENSE.md for details.

// Copyright (c) 2026 LMS Developer. All rights reserved.
using System.Net;
using System.Text.RegularExpressions;
using LinuxMadeSane.Application.Contracts.Security;

namespace LinuxMadeSane.Infrastructure.Services;

public sealed partial class LocalSshAdminService
{
    public Task<SshAdminOperationResult> StartQuickCheckAsync(ConsoleProof proof, CancellationToken token) =>
        StartTrialAsync(null, proof.User, proof, token);

    internal static bool CanRestrictToKeys(SshEffectiveSettings settings) =>
        settings.PublicKeyAuthentication && settings.AuthenticationMethods is "any" or "publickey";

    // Restrictive defaults only. Do not regenerate ports, PAM, forwarding, key exchange or Match sections.
    internal static string RestrictLogins(string? current, bool keys)
    {
        const string root = "PermitRootLogin no\nPermitEmptyPasswords no\n";
        const string publicKey = "PasswordAuthentication no\nKbdInteractiveAuthentication no\nAuthenticationMethods publickey\n";
        var baseline = current ?? "";
        if (baseline.StartsWith(root, StringComparison.Ordinal)) baseline = baseline[root.Length..];
        return root + (keys ? publicKey : "") + baseline;
    }

    private async Task VerifyQuickPolicyAsync(ConsoleProof change, CancellationToken token)
    {
        foreach (var context in new[] { "", "root", change.User })
        {
            var args = new List<string> { "-T" };
            if (context.Length > 0) args.AddRange(["-C", $"user={context},host=localhost,addr={change.Address}"]);
            var check = await RunAsync("/usr/sbin/sshd", args, true, "Check effective SSH login policy", token);
            EnsureSuccess(check, "Cannot verify the new SSH settings");
            var settings = ParseEffectiveSettings(check.StandardOutput);
            if (settings.PermitRootLogin != "no" || settings.PermitEmptyPasswords ||
                change.RequireKey && context != "root" && (!settings.PublicKeyAuthentication || settings.PasswordAuthentication ||
                    !settings.AuthenticationMethods.Split(' ').All(m => m.Split(',').Contains("publickey"))))
                throw new InvalidOperationException("An SSH configuration override prevented the proposed login policy. Check SSH Server.");
        }
    }

    // journalctl --since is inclusive. Begin at the next microsecond, not the next whole second.
    internal static string JournalAfter(DateTimeOffset since)
    {
        var micros = (since.UtcTicks - DateTimeOffset.UnixEpoch.UtcTicks) / TimeSpan.TicksPerMicrosecond + 1;
        return FormattableString.Invariant($"@{micros / 1000000}.{micros % 1000000:D6}");
    }

    public async Task VerifyClientLoginAsync(string user, IPAddress address, DateTimeOffset since,
        bool requireKey, CancellationToken token, int? leader = null)
    {
        if (!UserNamePattern.IsMatch(user) || user == "root" || IPAddress.IsLoopback(address))
            throw new InvalidOperationException("Use a named administrator from a separate computer.");
        var floor = timeProvider.GetUtcNow().AddMinutes(-3);
        if (since < floor) since = floor;
        List<string> args = ["--since", JournalAfter(since), "-u", "ssh.service", "-u", "sshd.service",
             "-n", "200", "--no-pager", "-o", "cat", "_UID=0", "_COMM=sshd", "_COMM=sshd-session"];
        if (leader.HasValue) args.Add($"_PID={leader.Value}");
        var result = await RunAsync("journalctl", args,
            true, "Check a new SSH login from the administrator's device", token);
        if (result.ExitCode != 0)
            throw new InvalidOperationException("Cannot verify the SSH journal. No change can be kept without login evidence.");
        if (!AcceptedClient(result.StandardOutput, user, address, requireKey))
            throw new InvalidOperationException($"Open a new {(requireKey ? "key-based " : "")}SSH connection as {user} from the same SSH device, then try again.");
    }

    internal static bool AcceptedClient(string journal, string user, IPAddress address, bool requireKey)
    {
        // A partial key acceptance (for example, before the MFA step) is insufficient.
        foreach (var line in SplitLines(journal))
        {
            var match = Regex.Match(line, @"^Accepted (publickey|password|keyboard-interactive(?:/pam)?) for (\S+) from (\S+) port \d+ ssh2(?:$|:)");
            if (match.Success && (!requireKey || match.Groups[1].Value == "publickey") &&
                match.Groups[2].Value == user && IPAddress.TryParse(match.Groups[3].Value, out var peer) &&
                peer.MapToIPv6().Equals(address.MapToIPv6())) return true;
        }
        return false;
    }
}
