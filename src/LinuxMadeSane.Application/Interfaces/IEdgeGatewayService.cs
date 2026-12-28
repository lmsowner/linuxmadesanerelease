// Copyright (c) 2026 LMS Developer. All rights reserved.
// Applicable licence and release scope: see LICENSE.md for details.

using LinuxMadeSane.Application.Contracts.EdgeGateway;
using LinuxMadeSane.Core.Models.Cloudflare;
using LinuxMadeSane.Core.Models.EdgeGateway;

namespace LinuxMadeSane.Application.Interfaces;

public interface IEdgeGatewayService
{
    Task<IReadOnlyList<EdgeGatewayRouteListItem>> ListRoutesAsync(CancellationToken cancellationToken = default);
    Task<EdgeGatewayDashboardViewModel> GetDashboardAsync(CancellationToken cancellationToken = default);
    Task<EdgeGatewayDashboardViewModel> GetDashboardSnapshotAsync(CancellationToken cancellationToken = default) =>
        GetDashboardAsync(cancellationToken);
    Task RefreshZoneDirectoryAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    async Task<EdgeGatewayCloudflareStatus> GetCloudflareStatusAsync(CancellationToken cancellationToken) =>
        (await GetDashboardAsync(cancellationToken)).Cloudflare;
    Task<EdgeGatewaySettingsEditor> GetSettingsEditorAsync(CancellationToken cancellationToken = default);
    Task SetOriginKeyExchangePolicyAsync(LinuxMadeSane.Core.Enums.HybridKeyExchangePolicy policy, CancellationToken cancellationToken = default);
    Task SaveSettingsAsync(EdgeGatewaySettingsEditor editor, CancellationToken cancellationToken = default);
    Task<EdgeGatewayRouteEditor> GetEditorAsync(Guid? routeId, CancellationToken cancellationToken = default);
    Task<EdgeGatewayRouteHostHeaderCheck> CheckRouteHostHeaderAsync(EdgeGatewayRouteEditor editor, CancellationToken cancellationToken = default);
    Task<EdgeGatewayRouteMappingReview> InspectRouteMappingAsync(EdgeGatewayRouteEditor editor, CancellationToken cancellationToken = default);
    Task<EdgeGatewayCloudflareRouteSetupResult> SaveAndPublishRouteAsync(EdgeGatewayRouteEditor editor, string reviewToken, bool overwriteConfirmed, CancellationToken cancellationToken = default);
    Task<Guid> SaveRouteAsync(EdgeGatewayRouteEditor editor, CancellationToken cancellationToken = default);
    Task DeleteRouteAsync(Guid routeId, CancellationToken cancellationToken = default);
    Task<EdgeGatewayDiagnosticResult> TestRouteAsync(Guid routeId, CancellationToken cancellationToken = default);
    Task<EdgeGatewayCaddyApplyResult> VerifyPublishedHybridAsync(Guid routeId, CancellationToken cancellationToken = default);
    Task<EdgeGatewayCaddyApplyResult> VerifyHybridOriginAsync(CancellationToken cancellationToken = default);
    Task<EdgeGatewayCaddyApplyResult> ApplyCaddyConfigurationAsync(CancellationToken cancellationToken = default);
    Task<EdgeGatewayCaddyApplyResult> RollbackCaddyConfigurationAsync(CancellationToken cancellationToken = default);
    Task<EdgeGatewayCaddyApplyResult> PanicDisableAllRoutesAsync(CancellationToken cancellationToken = default);
    Task<CloudflareValidationResult> ValidateCloudflareTokenAsync(string apiToken, bool saveToken, CancellationToken cancellationToken = default);
    Task<EdgeGatewayCloudflaredInstallResult> InstallCloudflaredAsync(CancellationToken cancellationToken = default);
    Task ResetSetupAsync(CancellationToken cancellationToken = default);
    Task<EdgeGatewayCloudflareSetupResult> ProvisionCloudflareDomainAsync(string domainName, bool replaceExistingDnsRecord, CancellationToken cancellationToken = default);
    Task<EdgeGatewayCloudflareRelayRemovalResult> CleanupCloudflareDomainRelayAsync(EdgeGatewayCloudflareRelayCleanupRequest request, CancellationToken cancellationToken = default);
    Task<EdgeGatewayCloudflareRelayRemovalResult> RemoveCloudflareDomainRelayAsync(string domainName, bool confirmed, CancellationToken cancellationToken = default);
    Task<EdgeGatewayCloudflareRouteSetupResult> ProvisionCloudflareRouteAsync(Guid routeId, bool replaceExistingDnsRecord, CancellationToken cancellationToken = default);
    Task DeletePublishedRouteAsync(Guid routeId, CancellationToken cancellationToken = default);
    Task<EdgeGatewayRemoteLmsRelaySetupResult> ProvisionPortalBrowserNamespaceAsync(string domainName, CancellationToken cancellationToken = default) => throw new NotSupportedException("Portal ingress is unavailable.");
    Task<EdgeGatewayRemoteLmsRelaySetupResult> ProvisionRemoteLmsRelayAsync(string domainName, string hostname, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<EdgeGatewayAuditEntry>> ListAuditEntriesAsync(EdgeGatewayAuditFilter filter, CancellationToken cancellationToken = default);
    Task<EdgeGatewayAuthCheckResult> EvaluateAuthAsync(EdgeGatewayAuthCheckContext context, CancellationToken cancellationToken = default);
    Task<EdgeGatewayTemporaryIpApprovalCompletionViewModel> ApproveTemporaryIpAsync(string token, CancellationToken cancellationToken = default);
    Task<EdgeGatewayTemporaryIpApprovalCompletionViewModel> BlockTemporaryIpAsync(string token, bool confirmed, CancellationToken cancellationToken = default);
    Task<string> BuildSafeReturnPathAsync(string targetUrl, CancellationToken cancellationToken = default);
    Task<bool> IsSafeReturnTargetAsync(string targetUrl, CancellationToken cancellationToken = default);
}
