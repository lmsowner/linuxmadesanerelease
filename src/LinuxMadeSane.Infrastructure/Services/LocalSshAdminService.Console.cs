// Copyright (c) 2026 LMS Developer. All rights reserved.
// Applicable licence and release scope: see LICENSE.md for details.

using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace LinuxMadeSane.Infrastructure.Services;

public sealed partial class LocalSshAdminService
{
    public sealed class ConsoleProof
    {
        internal ConsoleProof(string user, string session, int leader, IPAddress address, bool requireKey, DateTimeOffset issued)
            => (User, Session, Leader, Address, RequireKey, Issued) = (user, session, leader, address, requireKey, issued);

        public string User { get; }
        internal string Session { get; }
        internal int Leader { get; }
        public IPAddress Address { get; }
        internal bool RequireKey { get; }
        internal DateTimeOffset Issued { get; }
    }

    public async Task<ConsoleProof> VerifyConsoleAsync(string user, Guid code, DateTimeOffset issued,
        bool requireKey, CancellationToken token)
    {
        if (user == "root" || !UserNamePattern.IsMatch(user) || code == Guid.Empty)
            throw new InvalidOperationException("Choose a named SSH administrator.");
        CheckAge(issued);
        // Restrict by journald's trusted executable field. A syslog tag alone is user-controlled.
        var result = await RunAsync("journalctl",
            ["-b", "--since", $"@{issued.ToUnixTimeSeconds()}", "-n", "200", "--no-pager", "-o", "json",
             "--output-fields=_PID,_SYSTEMD_SESSION,MESSAGE", "--grep", $"LMS-{code:N}$|session opened for user root",
             "_EXE=/usr/bin/sudo", "_EXE=/usr/bin/sudo.ws", "_EXE=/usr/bin/sudo-rs", "_EXE=/usr/lib/cargo/bin/sudo"],
            true, "Verify sudo in the SSH console", token);
        if (result.ExitCode != 0 || FindConsole(result.StandardOutput, user, code) is not { } session)
            throw new InvalidOperationException("No successful sudo check found. Run the command in a new SSH terminal and leave it open. LMS needs access to the sudo and SSH journals.");
        var console = await ReadConsoleAsync(user, session, requireKey, issued, token);
        await VerifyClientLoginAsync(user, console.Address, issued, requireKey, token, console.Leader);
        return console;
    }

    internal static string? FindConsole(string journal, string user, Guid code)
    {
        // sudo and sudo-rs can emit these records in either order. Never join across processes.
        var opened = new HashSet<(string Session, string Pid)>();
        var commands = new List<(string Session, string Pid)>();
        foreach (var line in SplitLines(journal))
        {
            using var doc = JsonDocument.Parse(line);
            var row = doc.RootElement;
            if (!row.TryGetProperty("_SYSTEMD_SESSION", out var sid) || sid.GetString() is not string session ||
                !Regex.IsMatch(session, @"^[0-9]+$") || !row.TryGetProperty("_PID", out var pid) ||
                pid.GetString() is not string process || !row.TryGetProperty("MESSAGE", out var value) ||
                value.ValueKind != JsonValueKind.String) continue;
            var message = value.GetString()!.Trim();
            if (Regex.IsMatch(message, @"^pam_unix\(sudo:session\): session opened for user root\(uid=0\) by (?:"
                + Regex.Escape(user) + @")?\(uid=[1-9][0-9]*\)$"))
                opened.Add((session, process));
            if (Regex.IsMatch(message, "^" + Regex.Escape(user) + @"\s*:\s*TTY=(?:/dev/)?pts/[0-9]+ ; PWD=.* ; USER=root ; COMMAND=/usr/bin/true LMS-" + code.ToString("N") + "$"))
                commands.Add((session, process));
        }
        return commands.LastOrDefault(opened.Contains).Session;
    }

    public async Task RequireLiveConsoleAsync(ConsoleProof proof, CancellationToken token)
    {
        var current = await ReadConsoleAsync(proof.User, proof.Session, proof.RequireKey, proof.Issued, token);
        if (current.Leader != proof.Leader || !current.Address.Equals(proof.Address))
            throw new InvalidOperationException("The SSH session changed. Verify access again.");
    }

    private void CheckAge(DateTimeOffset issued)
    {
        var now = timeProvider.GetUtcNow();
        if (issued > now || now >= issued.AddMinutes(3))
            throw new InvalidOperationException("The SSH check expired. Start a new check.");
    }

    private async Task<ConsoleProof> ReadConsoleAsync(string user, string session, bool requireKey,
        DateTimeOffset issued, CancellationToken token)
    {
        var result = await RunAsync("loginctl", ["show-session", session, "--no-pager",
            "-p", "Name", "-p", "Active", "-p", "Service", "-p", "Remote", "-p", "Leader", "-p", "RemoteHost"],
            false, "Check the SSH console is still open", token);
        var fields = SplitLines(result.StandardOutput).Select(l => l.Split('=', 2))
            .Where(pair => pair.Length == 2).ToDictionary(pair => pair[0], pair => pair[1]);
        CheckAge(issued);
        if (result.ExitCode != 0 || fields.GetValueOrDefault("Name") != user ||
            fields.GetValueOrDefault("Service") != "sshd" || fields.GetValueOrDefault("Active") != "yes" ||
            fields.GetValueOrDefault("Remote") != "yes" || !int.TryParse(fields.GetValueOrDefault("Leader"), out var leader) ||
            leader <= 0 || !IPAddress.TryParse(fields.GetValueOrDefault("RemoteHost"), out var peer) || IPAddress.IsLoopback(peer))
            throw new InvalidOperationException("Keep a new SSH console open on another device as the selected administrator. LMS must be able to verify the session with loginctl.");
        return new(user, session, leader, peer, requireKey, issued);
    }
}
