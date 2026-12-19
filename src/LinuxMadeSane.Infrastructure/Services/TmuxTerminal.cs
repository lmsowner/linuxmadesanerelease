// Copyright (c) 2026 LMS Developer. All rights reserved.
// Applicable licence and release scope: see LICENSE.md for details.

using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using LinuxMadeSane.Core.Models;
using Renci.SshNet;

namespace LinuxMadeSane.Infrastructure.Services;

internal sealed record TmuxLaunch(string Command, string? ResumeDirectory = null);

internal static class TmuxTerminal
{
    // Keep LMS away from the login's default tmux server. Never use a client-supplied
    // session name, socket, directory or arbitrary tmux command.
    internal static string Socket(Guid hostId, string owner, string username)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes($"{hostId:N}\0{owner}\0{username}"));
        return "lms-" + Convert.ToHexStringLower(hash.AsSpan(0, 16));
    }

    internal static async Task<TmuxLaunch> PrepareAsync(SshClient client, Guid hostId, string owner,
        string username, TmuxChoice? choice, CancellationToken token)
    {
        var socket = Socket(hostId, owner, username);
        using var check = client.CreateCommand(
            $"command -v tmux >/dev/null || exit 127; tmux -L {socket} list-sessions " +
            "-F '#{session_name} #{session_attached} #{session_created} #{pane_current_command} #{pane_current_path}' 2>/dev/null || exit 1");
        check.CommandTimeout = TimeSpan.FromSeconds(6);
        await check.ExecuteAsync(token);
        if (check.ExitStatus == 127)
            throw new TmuxChoiceRequiredException(
                "tmux isn't installed or available for this login. Install it on this host to keep sessions running, or use SSH once.", [], true);

        // tmux returns 1 when there is no server yet. Starting a new session creates it.
        if (check.ExitStatus is not (0 or 1))
            throw new TmuxChoiceRequiredException("Could not check tmux on this host. Retry or use SSH once.", [], true);

        return Select(socket, check.Result, choice);
    }

    internal static TmuxLaunch Select(string socket, string listing, TmuxChoice? choice)
    {
        var detached = new List<DetachedTmuxSession>();
        foreach (var line in listing.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var fields = line.Split(' ', 5);
            if (fields.Length != 5 || fields[1] != "0" ||
                !fields[0].StartsWith("lms-", StringComparison.Ordinal) ||
                !Guid.TryParseExact(fields[0].AsSpan(4), "N", out var id) ||
                fields[0] != $"lms-{id:N}" ||
                !long.TryParse(fields[2], NumberStyles.None, CultureInfo.InvariantCulture, out var started) ||
                started > DateTimeOffset.MaxValue.ToUnixTimeSeconds()) continue;

            if (fields[3].Length > 128 || fields[4].Length > 4096 || line.Any(char.IsControl)) continue;
            detached.Add(new(id, DateTimeOffset.FromUnixTimeSeconds(started), fields[3], fields[4]));
        }
        detached.Sort((a, b) => b.StartedAtUtc.CompareTo(a.StartedAtUtc));
        var tmux = $"tmux -L {socket} -f /dev/null";
        if (choice?.ResumeId is Guid selected)
        {
            if (detached.FirstOrDefault(item => item.Id == selected) is not { } session)
                throw new TmuxChoiceRequiredException("That session has ended or is already in use.", detached);
            return new($"{tmux} attach-session -t =lms-{selected:N}", session.Directory);
        }
        if (choice is null && detached.Count != 0)
            throw new TmuxChoiceRequiredException("Resume a running tmux session or start a new one.", detached);

        return new($"{tmux} new-session -s lms-{Guid.NewGuid():N}");
    }
}
