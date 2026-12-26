// Copyright (c) 2026 LMS Developer. All rights reserved.
// Applicable licence and release scope: see LICENSE.md for details.

using LinuxMadeSane.Core.Abstractions;
using LinuxMadeSane.Core.Enums;
using LinuxMadeSane.Core.Models.RdpOptimizer;

namespace LinuxMadeSane.Infrastructure.Services;

internal static class HybridTlsProbe
{
    public static async Task<OperationLogEntry> VerifyAsync(ILinuxCommandRunner runner, string connectHost, int port,
        string serverName, CancellationToken cancellationToken)
    {
        var endpoint = connectHost.Contains(':') ? $"[{connectHost.Trim('[', ']')}]:{port}" : $"{connectHost}:{port}";
        var verification = System.Net.IPAddress.TryParse(serverName, out _) ? "-verify_ip" : "-verify_hostname";
        var result = await runner.RunAsync(new LinuxCommandRequest("openssl",
            ["s_client", "-brief", "-tls1_3", "-groups", "X25519MLKEM768", "-connect", endpoint,
             "-servername", serverName, verification, serverName, "-verify_return_error"],
            false, TimeSpan.FromSeconds(8), "Verify hybrid TLS with certificate validation")
            { StandardInputBytes = [], IsOptionalExternalTool = true }, false, cancellationToken);
        var output = result.StandardOutput + "\n" + result.StandardError;
        var success = result.ExitCode == 0 && output.Contains("TLSv1.3", StringComparison.Ordinal) &&
            output.Contains("Verification: OK", StringComparison.OrdinalIgnoreCase);
        var message = success ? $"Verified TLS 1.3 and X25519MLKEM768 for {serverName} at {endpoint}." :
            $"Hybrid TLS verification failed for {serverName} at {endpoint}. Check certificate trust, listener settings and local OpenSSL group support.";
        return new(result.CompletedAt, success ? OperationLogLevel.Success : OperationLogLevel.Error,
            message, result.CommandText, result.ExitCode, result.StandardOutput, result.StandardError);
    }
}
