// Copyright (c) 2026 LMS Developer. All rights reserved.
// Applicable licence and release scope: see LICENSE.md for details.

namespace LinuxMadeSane.Application.Contracts.Shares;

public sealed record ShareMountReconnectSummary(
    int ReconnectedNetworkMounts,
    IReadOnlyList<MountReconnectFailure> NetworkFailures,
    int ReconnectedSshfsMounts,
    IReadOnlyList<MountReconnectFailure> SshfsFailures)
{
    public int FailedNetworkMounts => NetworkFailures.Count;
    public int FailedSshfsMounts => SshfsFailures.Count;

    public int TotalReconnected => ReconnectedNetworkMounts + ReconnectedSshfsMounts;

    public int TotalFailed => FailedNetworkMounts + FailedSshfsMounts;
}

public sealed record MountReconnectFailure(string Source, string LocalFolder, string Guidance)
{
    // Never display raw command errors, which may include connection options and secrets.
    public static MountReconnectFailure From(string source, string folder, Exception error)
    {
        var message = error.Message;
        bool Has(string text) => message.Contains(text, StringComparison.OrdinalIgnoreCase);
        var guidance = message switch
        {
            _ when Has("saved credentials file is missing") =>
                "The saved login file is missing. Choose Edit mount, select the saved login and save again.",
            _ when Has("is mounted from") => "Another share is using this folder. Check the mount location.",
            _ when Has("permission denied") || Has("access denied") || Has("mount error(13)") =>
                "Access was denied. Check the saved login and folder permissions.",
            _ when error is TimeoutException or OperationCanceledException || Has("timed out") =>
                "The connection timed out. Check the server and try again.",
            _ when Has("no route to host") || Has("unreachable") || Has("could not resolve") =>
                "LMS could not reach the server. Check its address and network connection.",
            _ => "Check the server and folder settings, then choose Reconnect."
        };
        return new(source, folder, guidance);
    }

    public static string Status(int reconnected, IReadOnlyList<MountReconnectFailure> failures)
    {
        var lines = failures.Select(f => $"Couldn’t reconnect {f.Source} → {f.LocalFolder}. {f.Guidance}");
        if (reconnected > 0)
            lines = lines.Prepend(reconnected == 1 ? "Reconnected one saved mount." : $"Reconnected {reconnected} saved mounts.");
        return string.Join("\n", lines);
    }
}
