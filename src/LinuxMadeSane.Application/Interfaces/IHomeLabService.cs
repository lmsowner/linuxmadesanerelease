// Copyright (c) 2026 LMS Developer. All rights reserved.
// Applicable licence and release scope: see LICENSE.md for details.

using LinuxMadeSane.Application.Contracts.HomeLab;
using LinuxMadeSane.Core.Models.HomeLab;

namespace LinuxMadeSane.Application.Interfaces;

public interface IHomeLabService
{
    Task<IReadOnlyList<string>> GetProxyCertificateHostsAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<string>>([]);

    Task<IReadOnlyList<HomeLabAppInstallation>> GetProxyInstallationsAsync(CancellationToken ct = default) => throw new NotSupportedException();
    Task<HomeLabOperationResult> SaveProxyAsync(Guid? id, HomeLabInstallRequest request, CancellationToken ct = default, Guid? repairGatewayId = null) => throw new NotSupportedException();
    Task<HomeLabProxySettings> GetProxySettingsAsync(Guid id, CancellationToken ct = default) => throw new NotSupportedException();
    Task<HomeLabProxyObservation> GetProxyObservationAsync(Guid id, CancellationToken ct = default) => throw new NotSupportedException();
    Task<IReadOnlyList<string>> TestProxyAsync(Guid id, CancellationToken ct = default) => throw new NotSupportedException();
    Task RestoreProxyListenersAsync(CancellationToken ct) => Task.CompletedTask;
    Task<IReadOnlyList<HomeLabCleanupEntry>> ScanArchivedStorageAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException("Storage recovery is unavailable.");
    Task<IReadOnlyList<HomeLabCleanupEntry>> RestoreArchivedStorageAsync(string archiveId,CancellationToken cancellationToken = default) => throw new NotSupportedException("Storage recovery is unavailable.");
    Task<IReadOnlyList<HomeLabCleanupEntry>> ScanUnusedStorageAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException("Storage cleanup is unavailable.");
    Task<IReadOnlyList<HomeLabCleanupEntry>> CleanupUnusedStorageAsync(IReadOnlyList<string> names,CancellationToken cancellationToken = default) => throw new NotSupportedException("Storage cleanup is unavailable.");
    Task<HomeLabWorkspace> GetWorkspaceAsync(CancellationToken cancellationToken = default);
    Task<HomeLabWorkspace> GetWorkspaceSnapshotAsync(CancellationToken cancellationToken = default) =>
        GetWorkspaceAsync(cancellationToken);
    Task<IReadOnlyList<HomeLabRuntimeHealth>> RefreshRuntimeHealthAsync(CancellationToken cancellationToken = default);
    async Task<IReadOnlyList<HomeLabServiceEndpoint>> RefreshEndpointHealthAsync(Guid installationId, CancellationToken cancellationToken = default)
    {
        var workspace = await GetWorkspaceSnapshotAsync(cancellationToken);
        return workspace.Installations.FirstOrDefault(item => item.Id == installationId)?.ServiceEndpoints ?? [];
    }
    Task<HomeLabStorageRole> SaveStorageRoleAsync(string role, string hostPath, CancellationToken cancellationToken = default);
    Task<HomeLabOperationResult> ApplyStandardStorageAsync(CancellationToken cancellationToken = default);
    Task<HomeLabOperationResult> InstallAppAsync(HomeLabInstallRequest request, CancellationToken cancellationToken = default);
    Task<HomeLabOperationResult> InstallRecipeAsync(HomeLabRecipeInstallRequest request, CancellationToken cancellationToken = default);
    Task AssignRecipeRunAsync(HomeLabRecipeRunAssignment assignment, CancellationToken cancellationToken = default);
    Task<HomeLabVpnGatewayConfiguration> GetVpnGatewayConfigurationAsync(Guid installationId, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("VPN configuration editing is unavailable.");
    Task<HomeLabOperationResult> ReconfigureVpnGatewayAsync(Guid installationId, IReadOnlyDictionary<string, string> configuration, IReadOnlyDictionary<string, string> secretConfiguration, CancellationToken cancellationToken = default);
    Task<HomeLabOperationResult> SetNetworkRouteAsync(Guid installationId, bool useVpnGateway, Guid? gatewayInstallationId = null, CancellationToken cancellationToken = default);
    Task<HomeLabWebListener> SetWebListenersAsync(Guid installationId, Guid routeId, HomeLabWebListener original,
        IReadOnlyList<string> addresses, CancellationToken token = default) => throw new NotSupportedException();
    Task<HomeLabOperationResult> SetListenAddressAsync(Guid installationId, string listenAddress, CancellationToken cancellationToken = default);
    Task<HomeLabOperationResult> UpdateContainerSettingsAsync(Guid installationId, HomeLabContainerSettingsUpdate settings, CancellationToken cancellationToken = default);
    Task UpdatePublishedPortsAsync(Guid installationId, string containerId, IReadOnlyList<DockerPortBinding> bindings, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    Task<HomeLabOperationResult> SetBrowserEntryAsync(Guid installationId, string entry, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("Browser entry configuration is unavailable.");
    Task<HomeLabOperationResult> RestoreContainerSettingsAsync(Guid installationId, CancellationToken cancellationToken = default);
    Task<HomeLabDockerManagementDraft> GetDockerManagementDraftAsync(Guid installationId, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("Docker management handoff is unavailable.");
    Task<HomeLabDockerManagementDraft> SaveDockerManagementDraftAsync(Guid installationId, string composeYaml, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("Docker management handoff is unavailable.");
    Task<HomeLabDockerManagementDraft> HandOffToDockerManagerAsync(Guid installationId, string composeYaml, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("Docker management handoff is unavailable.");
    Task<int> HandOffHomeLabToDockerManagerAsync(CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("Docker management handoff is unavailable.");
    Task<HomeLabNetworkSecurity> GetNetworkSecurityAsync(Guid installationId, CancellationToken cancellationToken = default);
    Task<HomeLabOperationResult> SetStartOnBootAsync(IReadOnlyList<Guid> installationIds, bool enabled, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("Home Lab startup settings are unavailable.");
    Task<HomeLabOperationResult> ExecuteAsync(Guid installationId, HomeLabLifecycleAction action, CancellationToken cancellationToken = default);
    Task<HomeLabOperationResult> ExecuteAsync(Guid installationId, HomeLabLifecycleAction action, string containerId, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("Container ID verification is unavailable.");
    Task<HomeLabLogsResult> GetLogsAsync(Guid installationId, string containerId, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("Container ID verification is unavailable.");
    Task<HomeLabOperationResult> ResetCredentialsAsync(Guid installationId, CancellationToken cancellationToken = default);
    Task<HomeLabLogsResult> GetLogsAsync(Guid installationId, CancellationToken cancellationToken = default);
    Task<HomeLabEffectiveConfiguration?> GetEffectiveConfigurationAsync(Guid deploymentId, CancellationToken cancellationToken = default);
    Task<HomeLabConnectionGuide> GetConnectionGuideAsync(Guid installationId, CancellationToken cancellationToken = default);
    Task<HomeLabOperationResult> PublishExternalAccessAsync(Guid installationId, HomeLabEdgeGatewayRequest request, CancellationToken cancellationToken = default);
    Task<HomeLabOperationResult> UnpublishExternalAccessAsync(Guid installationId, CancellationToken cancellationToken = default);
    Task<HomeLabApplicationConfigInspection> InspectApplicationConfigAsync(Guid installationId, string? relativePath = null, CancellationToken cancellationToken = default);
    Task<HomeLabApplicationConfigRepairResult> RepairApplicationConfigAsync(Guid installationId, HomeLabApplicationConfigPatch patch, CancellationToken cancellationToken = default);
}
