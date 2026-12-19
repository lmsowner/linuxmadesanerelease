// Copyright (c) 2026 LMS Developer. All rights reserved.
// Applicable licence and release scope: see LICENSE.md for details.

using LinuxMadeSane.Core.Abstractions;
using LinuxMadeSane.Core.Models.RdpOptimizer;

namespace LinuxMadeSane.Infrastructure.Services;

internal sealed record OpenSshServerInspection(
    bool Installed, string Version, string ServiceName, bool Active, bool Valid, string ValidationMessage)
{
    internal static async Task<OpenSshServerInspection> ReadAsync(
        ILinuxCommandRunner runner, TimeSpan timeout, CancellationToken token)
    {
        var serviceName = File.Exists("/lib/systemd/system/sshd.service") || File.Exists("/etc/systemd/system/sshd.service")
            ? "sshd" : "ssh";
        var service = await runner.RunAsync(new LinuxCommandRequest("systemctl", ["is-active", serviceName],
            true, timeout, "Inspect SSH service state"), false, token);

        // A failed version query says nothing about whether sshd exists or accepts its configuration.
        var presence = await runner.RunAsync(new LinuxCommandRequest("bash",
            ["-c", "test -x /usr/sbin/sshd || type -P sshd >/dev/null"], false, timeout,
            "Locate the OpenSSH server"), false, token);
        if (presence.ExitCode != 0)
            return new(false, "Not detected", serviceName, service.ExitCode == 0, false,
                "LMS could not find the OpenSSH server executable (sshd) on this host.");

        var executable = File.Exists("/usr/sbin/sshd") ? "/usr/sbin/sshd" : "sshd";
        var validation = await runner.RunAsync(new LinuxCommandRequest(executable, ["-t"],
            true, timeout, "Validate current SSH configuration"), false, token);
        var version = await runner.RunAsync(new LinuxCommandRequest(executable, ["-V"],
            false, TimeSpan.FromSeconds(3), "Inspect OpenSSH version") { IsOptionalExternalTool = true }, false, token);

        // Older releases print a version banner alongside usage text and exit non-zero.
        var banner = new[] { version.StandardOutput, version.StandardError }
            .SelectMany(text => text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            .FirstOrDefault(line => line.StartsWith("OpenSSH_", StringComparison.Ordinal));
        return new(true, banner ?? "OpenSSH (version unavailable)", serviceName, service.ExitCode == 0,
            validation.ExitCode == 0, validation.ExitCode == 0
                ? "OpenSSH accepts the current configuration."
                : SftpSystemCommandHelper.BuildFailureDetail(validation));
    }
}
