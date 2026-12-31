// Copyright (c) 2026 LMS Developer. All rights reserved.
// Applicable licence and release scope: see LICENSE.md for details.

using System.Text;
using LinuxMadeSane.Core.Abstractions;
using LinuxMadeSane.Core.Security;
using LinuxMadeSane.Core.Models;
using LinuxMadeSane.Core.Models.Ai;
using LinuxMadeSane.Core.Models.RdpOptimizer;
using Microsoft.Extensions.Logging;

namespace LinuxMadeSane.Infrastructure.Services;

// Guardrail: host-aware command execution lives here. Callers should not branch on
// local-vs-remote execution themselves, because that duplicates transport behavior.
public sealed class ManagedHostCommandExecutionService(
    ManagedHostSshConnectionFactory sshConnectionFactory,
    ILinuxCommandRunner linuxCommandRunner,
    ILogger<ManagedHostCommandExecutionService> logger) : ICommandExecutionService, ICommandExecutionInputService, IManagedHostPublicKeyInstaller
{
    public async Task<CommandExecutionResult> InstallAsync(ManagedHost host, string publicKey, CancellationToken cancellationToken = default)
    {
        PortalOperationGuard.Demand(PortalOperation.AccountChange);
        if (string.IsNullOrWhiteSpace(publicKey)) throw new InvalidOperationException("A public key is required.");
        var command = SshAuthorizedKeyInstallCommandBuilder.Build(publicKey);
        if (!AiLocalMachine.IsLocalMachine(host.Id))
            return await ExecuteRemoteAsync(host, command, null, null, cancellationToken);

        if (string.IsNullOrWhiteSpace(host.Username) || host.Username.StartsWith('-') || host.Username.Any(char.IsWhiteSpace))
            throw new InvalidOperationException("Select the local Linux account for this key.");
        // The service cannot enter another user's private home. Start in / and
        // let sudo select the target account and its real home from passwd.
        // This is a typed key-install operation, not elevation of arbitrary chat commands.
        var result = await linuxCommandRunner.RunAsync(new LinuxCommandRequest(
            "sudo", ["-n", "-H", "-u", host.Username, "--", "/bin/sh", "-c", command],
            true, TimeSpan.FromSeconds(30), $"Install SSH public key for local account {host.Username}.", "/"), false, cancellationToken);
        var error = result.ExitCode == 0 ? result.StandardError :
            $"LMS could not install the key for local account '{host.Username}' using its service sudo access. Your existing login is unchanged. " + result.StandardError;
        return new(command, result.ExitCode, result.StandardOutput, error, result.StartedAt, result.CompletedAt);
    }

    public Task<CommandExecutionResult> InstallForLoginAsync(ManagedHost host, string publicKey, string username,
        ManagedHostConnectionSecrets? login, CancellationToken cancellationToken = default)
    {
        PortalOperationGuard.Demand(PortalOperation.AccountChange);
        if (AiLocalMachine.IsLocalMachine(host.Id) || string.IsNullOrWhiteSpace(username) ||
            (login is null ? username != host.Username : !login.HasAnyValue))
            throw new InvalidOperationException("Choose a remote SSH account with saved credentials.");
        var credentials = login is null ? ManagedHostSshCredentialRequest.Stored :
            new ManagedHostSshCredentialRequest(username, login.Password, login.PrivateKey, login.PrivateKeyPassphrase, false);
        var command = "if [ \"$(uname -s)\" = Linux ]; then " + SshAuthorizedKeyInstallCommandBuilder.Build(publicKey) +
            "; else echo 'LMS destination is not Linux'; fi";
        return ExecuteRemoteAsync(host, command, null, null, cancellationToken, credentials);
    }

    private static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan KeepAliveInterval = TimeSpan.FromSeconds(15);

    public Task<CommandExecutionResult> ExecuteAsync(
        ManagedHost host,
        string commandText,
        IProgress<CommandExecutionUpdate>? progress = null,
        CancellationToken cancellationToken = default)
        => ExecuteCoreAsync(host, commandText, null, progress, cancellationToken);

    public async Task<CommandExecutionResult> ExecuteAsync(
        ManagedHost host,
        string commandText,
        CommandExecutionInput input,
        IProgress<CommandExecutionUpdate>? progress = null,
        CancellationToken cancellationToken = default)
        => await ExecuteCoreAsync(host, commandText, input, progress, cancellationToken);

    private async Task<CommandExecutionResult> ExecuteCoreAsync(
        ManagedHost host,
        string commandText,
        CommandExecutionInput? input,
        IProgress<CommandExecutionUpdate>? progress,
        CancellationToken cancellationToken)
    {
        PortalOperationGuard.Demand(PortalOperation.TerminalCommand);
        cancellationToken.ThrowIfCancellationRequested();

        if (string.IsNullOrWhiteSpace(commandText))
        {
            throw new InvalidOperationException("A command is required.");
        }

        if (AiLocalMachine.IsLocalMachine(host.Id))
        {
            if (input is not null)
            {
                throw new InvalidOperationException("Command input is only supported for SSH host execution.");
            }

            return await ExecuteLocalAsync(host, commandText, progress, cancellationToken);
        }

        return await ExecuteRemoteAsync(host, commandText, input, progress, cancellationToken);
    }

    private async Task<CommandExecutionResult> ExecuteLocalAsync(
        ManagedHost host,
        string commandText,
        IProgress<CommandExecutionUpdate>? progress,
        CancellationToken cancellationToken)
    {
        var startedAt = DateTimeOffset.UtcNow;
        progress?.Report(new CommandExecutionStartedUpdate(commandText, startedAt));

        var result = await linuxCommandRunner.RunAsync(
            new LinuxCommandRequest(
                "/bin/sh",
                ["-lc", commandText],
                false,
                TimeSpan.FromMinutes(30),
                $"Execute command on {host.Name}.",
                host.DefaultWorkingDirectory),
            dryRun: false,
            cancellationToken);

        if (!string.IsNullOrWhiteSpace(result.StandardOutput))
        {
            progress?.Report(new CommandExecutionOutputUpdate(
                CommandExecutionOutputChannel.StandardOutput,
                result.StandardOutput,
                true,
                result.CompletedAt));
        }

        if (!string.IsNullOrWhiteSpace(result.StandardError))
        {
            progress?.Report(new CommandExecutionOutputUpdate(
                CommandExecutionOutputChannel.StandardError,
                result.StandardError,
                true,
                result.CompletedAt));
        }

        progress?.Report(new CommandExecutionCompletedUpdate(result.ExitCode, result.CompletedAt));

        return new CommandExecutionResult(
            commandText,
            result.ExitCode,
            result.StandardOutput,
            result.StandardError,
            result.StartedAt,
            result.CompletedAt);
    }

    private async Task<CommandExecutionResult> ExecuteRemoteAsync(
        ManagedHost host,
        string commandText,
        CommandExecutionInput? input,
        IProgress<CommandExecutionUpdate>? progress,
        CancellationToken cancellationToken,
        ManagedHostSshCredentialRequest? login = null)
    {
        var credentials = await sshConnectionFactory.ResolveCredentialsAsync(host, login ?? ManagedHostSshCredentialRequest.Stored, cancellationToken);

        var startedAt = DateTimeOffset.UtcNow;
        progress?.Report(new CommandExecutionStartedUpdate(commandText, startedAt));
        using var client = sshConnectionFactory.CreateSshClient(host, credentials, ConnectTimeout, KeepAliveInterval);

        try
        {
            logger.LogInformation("Executing SSH command for host {HostId}", host.Id);

            await client.ConnectAsync(cancellationToken);

            using var command = client.CreateCommand(commandText);
            command.CommandTimeout = TimeSpan.FromMinutes(30);

            var (output, error, exitStatus) = await ExecuteSshCommandAsync(command, input, progress, cancellationToken);
            var completedAt = DateTimeOffset.UtcNow;

            progress?.Report(new CommandExecutionCompletedUpdate(exitStatus, completedAt));

            return new CommandExecutionResult(
                commandText,
                exitStatus,
                output ?? string.Empty,
                error,
                startedAt,
                completedAt);
        }
        finally
        {
            if (client.IsConnected)
            {
                client.Disconnect();
            }
        }
    }

    internal static async Task<(string Output, string Error, int ExitCode)> ExecuteSshCommandAsync(
        Renci.SshNet.SshCommand command, CommandExecutionInput? input,
        IProgress<CommandExecutionUpdate>? progress, CancellationToken token)
    {
        var output = new StringBuilder();
        var error = new StringBuilder();
        // EndExecute reads command.Result, competing with our stdout pump and
        // consuming the bytes after its first 4096-byte buffer. ExecuteAsync only
        // waits for completion, leaving both streams exclusively to these readers.
        var execution = command.ExecuteAsync(token);
        var stdin = input is null ? Task.CompletedTask : WriteInputAsync(command.CreateInputStream(), input, token);
        var stdout = PumpStreamAsync(command.OutputStream, CommandExecutionOutputChannel.StandardOutput, output, progress, token);
        var stderr = PumpStreamAsync(command.ExtendedOutputStream, CommandExecutionOutputChannel.StandardError, error, progress, token);
        await Task.WhenAll(execution, stdout, stderr, stdin);
        if (!stdout.Result || !stderr.Result)
            return (string.Empty, CompleteCommandOutput.Failure, -1);
        return (output.ToString(), error.ToString(), command.ExitStatus ?? -1);
    }

    internal static async Task<bool> PumpStreamAsync(
        Stream stream, CommandExecutionOutputChannel channel, StringBuilder builder,
        IProgress<CommandExecutionUpdate>? progress, CancellationToken token)
    {
        using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: false, leaveOpen: true);
        return await CompleteCommandOutput.CopyAsync(reader, builder, false,
            progress is null ? null : chunk => progress.Report(new CommandExecutionOutputUpdate(
                channel, chunk, false, DateTimeOffset.UtcNow)), token);
    }

    private static async Task WriteInputAsync(
        Stream stream,
        CommandExecutionInput input,
        CancellationToken cancellationToken)
    {
        using (stream)
        {
            var bytes = Encoding.UTF8.GetBytes(input.Content);
            await stream.WriteAsync(bytes.AsMemory(0, bytes.Length), cancellationToken);
            await stream.FlushAsync(cancellationToken);
        }
    }
}
