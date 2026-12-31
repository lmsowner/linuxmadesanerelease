// Copyright (c) 2026 LMS Developer. All rights reserved.
// Applicable licence and release scope: see LICENSE.md for details.

// Copyright (c) 2026 LMS Developer. All rights reserved.
using LinuxMadeSane.Core.Models;
using LinuxMadeSane.Core.Enums;
using Renci.SshNet.Common;
using LinuxMadeSane.Infrastructure.Services.SshForwards;

namespace LinuxMadeSane.Infrastructure.Services;

public sealed class AccountLinkSshException(string message) : InvalidOperationException(message);

public sealed class AccountLinkSsh(SshForwardStore store, ManagedHostSshConnectionFactory connections)
{
    private const string Command = "/usr/bin/curl -q -fsS --max-time 20 --max-filesize 262144 --noproxy localhost --unix-socket " +
        CloudflareTokenSshSender.SocketPath + " --json @- localhost/account-link";

    // The channel already authenticated the registered endpoint. Do not start a second
    // connection or enable new sudo rights during a browser launch.
    public static async Task<string?> SendOnConnectedChannelAsync(Renci.SshNet.SshClient client, string json, CancellationToken token)
    {
        var reply = await ExchangeAsync(client, json, token);
        return reply.Success ? reply.Body : null;
    }

    private static async Task<(bool Success, bool Denied, string Body)> ExchangeAsync(
        Renci.SshNet.SshClient client, string json, CancellationToken token)
    {
        using var command = client.CreateCommand(client.ConnectionInfo.Username == "root" ? Command : "sudo -n -- " + Command);
        var pending = command.ExecuteAsync(token);
        await using (var input = command.CreateInputStream())
            await input.WriteAsync(System.Text.Encoding.UTF8.GetBytes(json), token);
        await pending;
        return (command.ExitStatus == 0, command.Error.Contains("sudo:", StringComparison.OrdinalIgnoreCase), command.Result);
    }

    public async Task EnableAsync(ManagedHost destination, ManagedHostSshCredentials credentials, CancellationToken token)
    {
        var name = credentials.Username;
        if (!System.Text.RegularExpressions.Regex.IsMatch(name, @"\A[a-z_][a-z0-9_-]*\z"))
            throw new InvalidOperationException("This Linux username requires manual sudo configuration.");
        // Managed updates may replace only the application. Use the provisioning script shipped
        // in this release, including on destinations without a separate root-installed launcher.
        using var stream = typeof(AccountLinkSsh).Assembly.GetManifestResourceStream("Lms.AccountLink.Configure")
            ?? throw new InvalidOperationException("The LMS account-link setup script is missing from this release.");
        using var reader = new StreamReader(stream);
        var script = await reader.ReadToEndAsync(token);
        var result = await PrivilegedSshInput.SendAsync(store, destination, credentials,
            "/bin/sh -s -- enable " + name, script,
            (_, _) => Task.FromResult(string.IsNullOrEmpty(credentials.Password) ? null : credentials.Password + "\n"), token);
        if (result.Code != 0)
            throw new InvalidOperationException("Ask a destination administrator to enable account linking for the saved SSH user. The dynamic URL remains available.");
    }

    public async Task<string> RegisterManagementAsync(ManagedHost host, ManagedHostSshCredentials credentials, string request, CancellationToken token)
    {
        const string command = "/usr/bin/curl -q -fsS --max-time 20 --max-filesize 4096 --noproxy localhost --unix-socket " +
            CloudflareTokenSshSender.SocketPath + " --json @- localhost/management-registration";
        var result = await PrivilegedSshInput.SendAsync(store, host, credentials, command, request,
            (_, _) => Task.FromResult(string.IsNullOrEmpty(credentials.Password) ? null : credentials.Password + "\n"), token);
        if (result.Code == 255)
            throw new InvalidOperationException($"SSH could not connect to {host.Name} as {credentials.Username}. Check the SSH endpoint and saved credentials, or use a device registration below.");
        if (result.SudoDenied && result.Code != 0)
            throw new InvalidOperationException($"SSH connected, but sudo on {host.Name} rejected the request for {credentials.Username}. Use a device registration below or check this user’s sudo access.");
        if (result.Code != 0) throw new InvalidOperationException("Could not register through the existing SSH administrator connection. Update the destination or use a registration from its LMS Connect settings.");
        return result.Reply;
    }

    public async Task<string> SendAsync(ManagedHost destination, ManagedHostSshCredentials credentials, string request, CancellationToken cancellation)
    {
        // Use the same endpoint trust and key exchange policy as Terminal. Only the
        // selected personal credentials may authorise an interactive account link.
        var mode = (string.IsNullOrEmpty(credentials.PrivateKey), string.IsNullOrEmpty(credentials.Password)) switch
        {
            (true, false) => AuthenticationType.Password,
            (false, true) => AuthenticationType.PrivateKey,
            (false, false) => AuthenticationType.Conditional,
            _ => throw new AccountLinkSshException("Choose an SSH login with a password or private key.")
        };
        try
        {
            using var client = connections.CreateSshClient(destination,
                credentials with { AuthenticationTypeOverride = mode }, TimeSpan.FromSeconds(12));
            await client.ConnectAsync(cancellation);
            var result = await ExchangeAsync(client, request, cancellation);
            if (result.Success) return result.Body.Trim();
            if (result.Denied)
                throw new AccountLinkSshException($"SSH connected as {credentials.Username}, but this login cannot link accounts on the destination.");
            throw new AccountLinkSshException("SSH connected, but the destination could not complete the account link.");
        }
        catch (SshAuthenticationException)
        {
            throw new AccountLinkSshException($"The destination rejected the SSH login for {credentials.Username}. Choose another login or update the saved credentials.");
        }
        catch (Exception error) when (error is SshException or System.Net.Sockets.SocketException or TimeoutException)
        {
            cancellation.ThrowIfCancellationRequested();
            throw new AccountLinkSshException("Could not establish a verified SSH connection. Check the host address and SSH host key before retrying.");
        }
    }
}

internal static class PrivilegedSshInput
{
    internal static async Task<(int Code, string Reply, bool SudoDenied)> SendAsync(SshForwardStore store, ManagedHost destination,
        ManagedHostSshCredentials credentials, string command, string inputData, Func<string, CancellationToken, Task<string?>> passwordForSudo,
        CancellationToken cancellation)
    {
        SshForwardDefinition.Host(destination.Hostname, "destination");
        if (!OperatingSystem.IsLinux()) throw new PlatformNotSupportedException();
        var mode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
        Directory.CreateDirectory(store.DirectoryPath, mode);
        var runtime = Directory.CreateTempSubdirectory("lms-admin-").FullName;
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            timeout.CancelAfter(TimeSpan.FromSeconds(90));
            var args = new List<string> { "-T", "-F", "/dev/null", "-o", "StrictHostKeyChecking=accept-new",
                "-o", "UserKnownHostsFile=" + Path.Combine(store.DirectoryPath, "known_hosts"), "-o", "GlobalKnownHostsFile=/dev/null", "-o", "UpdateHostKeys=no", "-o", "ConnectTimeout=12",
                "-o", "IdentityAgent=none", "-o", "ForwardAgent=no", "-o", "IdentitiesOnly=yes", "-o", "NumberOfPasswordPrompts=1" };
            if (!string.IsNullOrEmpty(credentials.PrivateKey)) args.AddRange(["-i", "LMS_MEMORY_KEY"]);
            else args.AddRange(["-o", "PubkeyAuthentication=no"]);
            args.AddRange(["-p", destination.Port.ToString(), "-l", credentials.Username, "--", destination.Hostname]);

            async Task<(int Code, string Reply, bool SudoDenied)> RunAsync(string prefix, string input)
            {
                var trust = new ManagedSshHostTrust(store.DirectoryPath, destination.Hostname, destination.Port);
                using var process = await trust.StartNativeAsync(() => SshForwardProcessFactory.StartOpenSshAsync(runtime, [..args, prefix + command],
                    credentials.PrivateKey, credentials.Password, credentials.PrivateKeyPassphrase, input, timeout.Token), timeout.Token);
                var stdout = process.StandardOutput.ReadToEndAsync();
                var stderr = process.StandardError.ReadToEndAsync();
                try { await process.WaitForExitAsync(timeout.Token); }
                finally { if (!process.HasExited) process.Kill(true); }
                return (process.ExitCode, (await stdout).Trim(), (await stderr).Contains("sudo:", StringComparison.OrdinalIgnoreCase));
            }

            var root = credentials.Username == "root";
            var result = await RunAsync(root ? "" : "sudo -n -- ", inputData);
            if (!root && result.Code != 0 && result.SudoDenied)
            {
                var password = await passwordForSudo(credentials.Username, timeout.Token);
                if (password != null) result = await RunAsync("sudo -S -p '' -- ", password + inputData);
            }
            return result;
        }
        finally { Directory.Delete(runtime, recursive: true); }
    }
}
