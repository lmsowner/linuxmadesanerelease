// Copyright (c) 2026 LMS Developer. All rights reserved.
// Applicable licence and release scope: see LICENSE.md for details.

using LinuxMadeSane.Core.Abstractions;
using LinuxMadeSane.Core.Models.RdpOptimizer;
using LinuxMadeSane.Core.Models.SftpServer;

namespace LinuxMadeSane.Infrastructure.Services;

public sealed class LocalSftpServerInspectionService(
    ISftpServerStore store,
    ISshdConfigService sshdConfigService,
    ILinuxCommandRunner commandRunner) : ISftpServerInspectionService
{
    private static readonly TimeSpan CommandTimeout = TimeSpan.FromSeconds(20);

    public async Task<SftpHostConfiguration> InspectAsync(CancellationToken cancellationToken = default)
    {
        var settings = await store.GetSettingsAsync(cancellationToken);
        var users = await store.ListUsersAsync(cancellationToken);
        var warnings = new List<string>();

        var supportsDropIn = await sshdConfigService.SupportsDropInConfigurationAsync(cancellationToken);
        if (settings.PreferDropInConfiguration && !supportsDropIn)
        {
            warnings.Add("OpenSSH drop-in configuration is not available, so LMS will need to manage a marked block inside sshd_config.");
        }

        var server = await OpenSshServerInspection.ReadAsync(commandRunner, CommandTimeout, cancellationToken);
        if (!server.Valid)
        {
            warnings.Add(server.ValidationMessage);
        }

        var missingGroups = new List<string>();
        foreach (var group in SftpServerDefaults.ManagedGroups)
        {
            var getent = await commandRunner.RunAsync(
                new LinuxCommandRequest(
                    "getent",
                    ["group", group],
                    false,
                    CommandTimeout,
                    $"Inspect Linux group {group}"),
                dryRun: false,
                cancellationToken);

            if (getent.ExitCode != 0)
            {
                missingGroups.Add(group);
            }
        }

        var effectiveManagedConfigPath = settings.PreferDropInConfiguration && supportsDropIn
            ? settings.ManagedConfigPath
            : SftpServerDefaults.MainSshdConfigPath;
        var managedConfigPresent = effectiveManagedConfigPath == SftpServerDefaults.MainSshdConfigPath
            ? await MainConfigContainsManagedBlockAsync(cancellationToken)
            : File.Exists(effectiveManagedConfigPath);

        var isBasePathPresent = Directory.Exists(settings.BasePath);
        if (!isBasePathPresent)
        {
            warnings.Add($"The SFTP base path '{settings.BasePath}' does not exist yet.");
        }

        return new SftpHostConfiguration(
            settings,
            server.Installed,
            server.Installed ? server.Version : string.Empty,
            server.Active,
            server.ServiceName,
            supportsDropIn,
            effectiveManagedConfigPath,
            SftpServerDefaults.MainSshdConfigPath,
            managedConfigPresent,
            isBasePathPresent,
            server.Valid,
            server.ValidationMessage,
            users.Count,
            missingGroups,
            warnings);
    }

    private static async Task<bool> MainConfigContainsManagedBlockAsync(CancellationToken cancellationToken)
    {
        if (!File.Exists(SftpServerDefaults.MainSshdConfigPath))
        {
            return false;
        }

        var mainConfig = await File.ReadAllTextAsync(SftpServerDefaults.MainSshdConfigPath, cancellationToken);
        return mainConfig.Contains(SftpServerDefaults.ManagedConfigStartMarker, StringComparison.Ordinal) &&
               mainConfig.Contains(SftpServerDefaults.ManagedConfigEndMarker, StringComparison.Ordinal);
    }
}
