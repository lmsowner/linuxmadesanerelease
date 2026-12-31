// Copyright (c) 2026 LMS Developer. All rights reserved.
// Applicable licence and release scope: see LICENSE.md for details.

using LinuxMadeSane.Core.Abstractions;
using LinuxMadeSane.Core.Security;
using LinuxMadeSane.Core.Models;
using Microsoft.Extensions.Logging;

namespace LinuxMadeSane.Infrastructure.Services;

public sealed class SshCommandExecutionService(
    ManagedHostSshConnectionFactory sshConnectionFactory,
    ILogger<SshCommandExecutionService> logger) : ICommandExecutionService
{
    private static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan KeepAliveInterval = TimeSpan.FromSeconds(15);

    public async Task<CommandExecutionResult> ExecuteAsync(
        ManagedHost host,
        string commandText,
        IProgress<CommandExecutionUpdate>? progress = null,
        CancellationToken cancellationToken = default)
    {
        PortalOperationGuard.Demand(PortalOperation.TerminalCommand);
        cancellationToken.ThrowIfCancellationRequested();

        if (string.IsNullOrWhiteSpace(commandText))
        {
            throw new InvalidOperationException("A command is required.");
        }

        var credentials = await sshConnectionFactory.ResolveStoredCredentialsAsync(host, cancellationToken);

        var startedAt = DateTimeOffset.UtcNow;
        progress?.Report(new CommandExecutionStartedUpdate(commandText, startedAt));
        using var client = sshConnectionFactory.CreateSshClient(host, credentials, ConnectTimeout, KeepAliveInterval);

        try
        {
            logger.LogInformation("Executing SSH command for host {HostId}", host.Id);

            await client.ConnectAsync(cancellationToken);

            using var command = client.CreateCommand(commandText);
            command.CommandTimeout = TimeSpan.FromMinutes(30);

            var (output, error, exitStatus) = await ManagedHostCommandExecutionService.ExecuteSshCommandAsync(
                command, null, progress, cancellationToken);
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
}
