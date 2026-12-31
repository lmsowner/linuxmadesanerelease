// Copyright (c) 2026 LMS Developer. All rights reserved.
// Applicable licence and release scope: see LICENSE.md for details.

using System.Net;
using System.Net.Sockets;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using LinuxMadeSane.Application.Contracts.EdgeGateway;
using LinuxMadeSane.Application.Interfaces;
using LinuxMadeSane.Application.Services;
using LinuxMadeSane.Core.Abstractions;
using LinuxMadeSane.Core.Enums;
using LinuxMadeSane.Core.Models;
using LinuxMadeSane.Core.Models.Ai;
using LinuxMadeSane.Core.Models.Cloudflare;
using LinuxMadeSane.Core.Models.EdgeGateway;

namespace LinuxMadeSane.Application.Services.EdgeGateway;

public sealed partial class EdgeGatewayService(
    IEdgeGatewayStore store,
    IEdgeGatewayCaddyManager caddyManager,
    ICaddyIntegrationService caddyIntegrationService,
    EdgeGatewayCaddyfileGenerator caddyfileGenerator,
    IExposedServiceManager exposedServiceManager,
    ICloudflareExposureStore cloudflareExposureStore,
    ISecretStore secretStore,
    ICloudflareTunnelService cloudflareTunnelService,
    ICloudflareDnsService cloudflareDnsService,
    ICommandExecutionService commandExecutionService,
    CloudflareIntegrationOptions cloudflareOptions,
    IEdgeGatewaySettingsStore settingsStore,
    IEdgeGatewayTemporaryIpApprovalService temporaryIpApprovalService,
    EdgeGatewayOptions options,
    ILocalHttpServiceProxyCompatibilityService? proxyCompatibility = null,
    EdgeGatewayZoneDirectory? zoneDirectory = null, ICloudflareZoneService? zoneReader = null, INetworkAddressLists? addressLists = null,
    IEdgeGatewayGuestLease? guestLease = null) : IEdgeGatewayService
{
    private const int StatusOk = 200;
    private const int StatusFound = 302;
    private const int StatusForbidden = 403;
    private const int StatusNotFound = 404;
    private static readonly TimeSpan AuditDeduplicationWindow = TimeSpan.FromMinutes(5);

    public async Task<IReadOnlyList<EdgeGatewayRouteListItem>> ListRoutesAsync(CancellationToken cancellationToken = default) =>
        (await store.ListRoutesAsync(cancellationToken)).Select(MapListItem).ToArray();

    public async Task<EdgeGatewayDashboardViewModel> GetDashboardAsync(CancellationToken cancellationToken = default)
    {
        var settings = await GetGatewaySettingsAsync(cancellationToken);
        var routes = await store.ListRoutesAsync(cancellationToken);
        var auditEntries = CollapseRepeatedAuditEntries(
                await store.ListAuditEntriesAsync(take: 250, cancellationToken: cancellationToken))
            .Take(80)
            .ToArray();
        var connectorStatusTask = TryInspectLocalCloudflaredConnectorAsync(cancellationToken);
        var cloudflareTask = BuildCloudflareStatusAsync(settings, connectorStatusTask, cancellationToken);
        var runtimeTask = BuildRuntimeStatusAsync(connectorStatusTask, cancellationToken);

        await Task.WhenAll(cloudflareTask, runtimeTask);
        var cloudflare = await cloudflareTask;
        var runtime = await runtimeTask;
        return BuildDashboard(settings, routes, auditEntries, cloudflare, runtime);
    }

    public async Task<EdgeGatewayDashboardViewModel> GetDashboardSnapshotAsync(
        CancellationToken cancellationToken = default)
    {
        var settings = await GetGatewaySettingsAsync(cancellationToken);
        var routes = await store.ListRoutesAsync(cancellationToken);
        var auditEntries = CollapseRepeatedAuditEntries(
                await store.ListAuditEntriesAsync(take: 250, cancellationToken: cancellationToken))
            .Take(80)
            .ToArray();
        var exposureSettings = await cloudflareExposureStore.GetSettingsAsync(
            AiLocalMachine.ManagedHostId,
            cancellationToken);
        var cloudflare = new EdgeGatewayCloudflareStatus(
            !string.IsNullOrWhiteSpace(exposureSettings?.ApiTokenSecretReference),
            false,
            "Refreshing Cloudflare status...",
            []);
        var runtime = new EdgeGatewayRuntimeStatus(
            new EdgeGatewayRuntimeComponentStatus(
                EdgeGatewayDiagnosticStatus.Warning,
                "Caddy",
                "Checking Caddy status..."),
            new EdgeGatewayRuntimeComponentStatus(
                EdgeGatewayDiagnosticStatus.Warning,
                "cloudflared",
                "Checking cloudflared status..."),
            false,
            "Refreshing local edge runtime status...");

        return BuildDashboard(settings, routes, auditEntries, cloudflare, runtime);
    }

    private EdgeGatewayDashboardViewModel BuildDashboard(
        EdgeGatewaySettings settings,
        IReadOnlyList<EdgeGatewayRoute> routes,
        IReadOnlyList<EdgeGatewayAuditEntry> auditEntries,
        EdgeGatewayCloudflareStatus cloudflare,
        EdgeGatewayRuntimeStatus runtime)
    {
        var gatewaySubdomain = settings.GatewaySubdomain;
        var generatedCaddyfile = caddyfileGenerator.Generate(routes, settings.OriginKeyExchangePolicy);
        var firstDomain = routes.Select(static route => route.DomainName)
            .Concat(cloudflare.Domains.Select(static domain => domain.GatewayDomainName))
            .FirstOrDefault(static domain => !string.IsNullOrWhiteSpace(domain));
        var tunnelSnippet = string.IsNullOrWhiteSpace(firstDomain)
            ? "Add a route domain first, then LMS can generate the matching cloudflared ingress snippet."
            : caddyfileGenerator.GenerateCloudflareTunnelSnippet(firstDomain);

        return new EdgeGatewayDashboardViewModel(
            new EdgeGatewaySettingsViewModel(
                gatewaySubdomain,
                $"{gatewaySubdomain}.example.com"),
            routes.Select(MapListItem).ToArray(),
            auditEntries,
            cloudflare,
            runtime,
            generatedCaddyfile,
            tunnelSnippet,
            $"Create a scoped proxied wildcard record such as *.{gatewaySubdomain}.example.com -> <tunnel-id>.cfargotunnel.com");
    }

    public async Task<EdgeGatewaySettingsEditor> GetSettingsEditorAsync(CancellationToken cancellationToken = default)
    {
        var settings = await GetGatewaySettingsAsync(cancellationToken);
        return new EdgeGatewaySettingsEditor
        {
            OriginKeyExchangePolicy = settings.OriginKeyExchangePolicy,
            GatewaySubdomain = settings.GatewaySubdomain
        };
    }

    public async Task SaveSettingsAsync(EdgeGatewaySettingsEditor editor, CancellationToken cancellationToken = default)
    {
        var current = await GetGatewaySettingsAsync(cancellationToken);
        var gatewaySubdomain = NormalizeGatewaySubdomain(editor.GatewaySubdomain);
        await settingsStore.SaveAsync(current with
        {
            GatewaySubdomain = gatewaySubdomain,
            UpdatedAtUtc = DateTimeOffset.UtcNow
        }, cancellationToken);
    }

    private static readonly SemaphoreSlim OriginPolicyGate = new(1, 1);

    public async Task SetOriginKeyExchangePolicyAsync(HybridKeyExchangePolicy policy, CancellationToken cancellationToken = default)
    {
        if (!Enum.IsDefined(policy) || (policy != HybridKeyExchangePolicy.SystemDefault &&
            !ResolveCaddyServiceUrl().StartsWith("https://", StringComparison.OrdinalIgnoreCase)))
            throw new InvalidOperationException("Choose an HTTPS origin to configure TLS key exchange.");
        await OriginPolicyGate.WaitAsync(cancellationToken);
        try
        {
            var current = await GetGatewaySettingsAsync(cancellationToken);
            var routes = await store.ListRoutesAsync(cancellationToken);
            var apply = await caddyManager.ApplyAsync(caddyfileGenerator.Generate(routes, policy), cancellationToken);
            if (!apply.Success) throw new InvalidOperationException(apply.Summary);
            try
            {
                if (policy == HybridKeyExchangePolicy.RequireHybrid)
                {
                    var probe = await VerifyHybridOriginAsync(cancellationToken);
                    if (!probe.Success) throw new InvalidOperationException(probe.Summary);
                }
                await settingsStore.SaveOriginPolicyAsync(current with { OriginKeyExchangePolicy = policy, UpdatedAtUtc = DateTimeOffset.UtcNow }, cancellationToken);
            }
            catch (Exception failure)
            {
                var restore = await caddyManager.ApplyAsync(caddyfileGenerator.Generate(routes, current.OriginKeyExchangePolicy), CancellationToken.None);
                if (!restore.Success) throw new InvalidOperationException($"{failure.Message} Could not restore origin settings: {restore.Summary}", failure);
                throw;
            }
        }
        finally { OriginPolicyGate.Release(); }
    }

    public Task<CloudflareValidationResult> ValidateCloudflareTokenAsync(
        string apiToken,
        bool saveToken,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(apiToken))
        {
            throw new InvalidOperationException("Paste a Cloudflare API token before validating.");
        }

        return exposedServiceManager.ValidateTokenAsync(
            AiLocalMachine.ManagedHostId,
            CloudflareTokenSetup.NormalizeToken(apiToken),
            saveToken,
            cancellationToken);
    }

    public async Task<EdgeGatewayCloudflaredInstallResult> InstallCloudflaredAsync(
        CancellationToken cancellationToken = default)
    {
        var connectorStatus = await TryInspectLocalCloudflaredConnectorAsync(cancellationToken);
        if (connectorStatus is { IsInstalled: true, IsRunning: true })
        {
            return new EdgeGatewayCloudflaredInstallResult(
                true,
                true,
                true,
                true,
                "cloudflared is already installed and its connector service is running.");
        }

        if (connectorStatus is { IsInstalled: true })
        {
            var startResult = await TryStartLocalCloudflaredServiceAsync("the configured tunnel", cancellationToken);
            return new EdgeGatewayCloudflaredInstallResult(
                startResult.Succeeded,
                true,
                true,
                startResult.Succeeded,
                startResult.Summary);
        }

        if (connectorStatus is { IsBinaryInstalled: true })
        {
            return new EdgeGatewayCloudflaredInstallResult(
                true,
                true,
                false,
                false,
                "cloudflared is already installed. Set up a relay to attach it to a Cloudflare tunnel and start the connector service.");
        }

        try
        {
            var result = await commandExecutionService.ExecuteAsync(
                AiLocalMachine.CreateManagedHost(),
                WrapShellCommand(BuildEnsureCloudflaredInstalledScript()),
                cancellationToken: cancellationToken);
            if (!result.IsSuccess)
            {
                return new EdgeGatewayCloudflaredInstallResult(
                    false,
                    false,
                    false,
                    false,
                    $"cloudflared could not be installed: {FirstNonEmpty(result.StandardError, result.StandardOutput, $"exit {result.ExitCode}")}");
            }

            return new EdgeGatewayCloudflaredInstallResult(
                true,
                true,
                false,
                false,
                "cloudflared is installed. Set up a relay to attach it to a Cloudflare tunnel and start the connector service.");
        }
        catch (Exception exception)
        {
            return new EdgeGatewayCloudflaredInstallResult(
                false,
                false,
                false,
                false,
                $"cloudflared installation could not be run on this LMS host: {exception.Message}");
        }
    }

    public async Task ResetSetupAsync(CancellationToken cancellationToken = default)
    {
        var current = await GetGatewaySettingsAsync(cancellationToken);
        var routes = await store.ListRoutesAsync(cancellationToken);
        await ResetLiveCloudflareResourcesAsync(current, routes, cancellationToken);

        try
        {
            foreach (var route in routes)
                await store.DeleteRouteAsync(route.Id, cancellationToken);
            var caddyApplyResult = await ApplyCaddyConfigurationAsync(cancellationToken);
            if (!caddyApplyResult.Success)
                throw new InvalidOperationException($"Cloudflare resources were reset, but Caddy did not reload cleanly: {caddyApplyResult.Summary}");
        }
        catch
        {
            // Retain the route inventory for retry when local apply fails after remote cleanup.
            foreach (var route in routes) await store.SaveRouteAsync(route, CancellationToken.None);
            throw;
        }

        // This credential is shared with Cloudflare exposures. Resetting Edge Gateway
        // must not erase it or strand unrelated services without management access.

        var now = DateTimeOffset.UtcNow;
        await settingsStore.SaveAsync(
            current with
            {
                GatewaySubdomain = EdgeGatewayDefaultNamespace.BuildForMachineName(Environment.MachineName),
                TunnelInstanceId = Guid.NewGuid().ToString("N"),
                UpdatedAtUtc = now
            },
            cancellationToken);
    }

    private async Task ResetLiveCloudflareResourcesAsync(
        EdgeGatewaySettings settings,
        IReadOnlyList<EdgeGatewayRoute> routes,
        CancellationToken cancellationToken)
    {
        // Missing credentials cannot prove that remote resources have been removed.
        // Leave both local inventory and tunnel identity intact so cleanup can be retried.
        var apiToken = await ResolveSavedCloudflareTokenAsync(cancellationToken);
        var validation = await exposedServiceManager.ValidateTokenAsync(AiLocalMachine.ManagedHostId, null, cancellationToken);
        if (validation.Zones.Count == 0)
            throw new InvalidOperationException("Cloudflare returned no manageable zones. Reset stopped; saved routes and credentials were retained.");
        foreach (var zone in validation.Zones)
        {
            var account = ResolveCloudflareAccount(validation.Accounts, zone);
            if (account is null)
            {
                throw new InvalidOperationException($"Cloudflare did not return an account that owns {zone.Name}.");
            }

            await ResetLiveCloudflareZoneAsync(apiToken, account, zone, settings, routes, cancellationToken);
        }
    }

    private async Task ResetLiveCloudflareZoneAsync(
        string apiToken,
        CloudflareAccount account,
        CloudflareZone zone,
        EdgeGatewaySettings settings,
        IReadOnlyList<EdgeGatewayRoute> routes,
        CancellationToken cancellationToken)
    {
        string gatewayDomainName;
        try
        {
            gatewayDomainName = BuildGatewayDomainName(zone.Name, settings.GatewaySubdomain);
        }
        catch (InvalidOperationException)
        {
            return;
        }

        var wildcardHostname = $"*.{gatewayDomainName}";
        var tunnelBaseName = BuildEdgeTunnelBaseName(gatewayDomainName, settings.TunnelInstanceId);
        var tunnels = await cloudflareTunnelService.ListTunnelsAsync(apiToken, account.Id, cancellationToken);
        var records = await cloudflareDnsService.ListRecordsAsync(apiToken, zone.Id, cancellationToken);
        var relayNamespaceTunnelIds = records
            .Where(record => record.Type.Equals("CNAME", StringComparison.OrdinalIgnoreCase) &&
                             IsDnsRecordInRelayNamespace(record, gatewayDomainName))
            .Select(record => TryExtractTunnelIdFromDnsTarget(record.Content))
            .Where(static tunnelId => !string.IsNullOrWhiteSpace(tunnelId))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var ownedTunnels = tunnels
            .Where(tunnel => !tunnel.IsDeleted &&
                             tunnel.Name.Equals(tunnelBaseName, StringComparison.OrdinalIgnoreCase))
            .ToArray();
        if (relayNamespaceTunnelIds.Any(id => !ownedTunnels.Any(tunnel => tunnel.Id.Equals(id, StringComparison.OrdinalIgnoreCase))))
            throw new InvalidOperationException($"Reset stopped: {gatewayDomainName} references a tunnel whose ownership by this LMS cannot be verified. No resources in this zone were removed.");
        var ownedTunnelDnsTargets = ownedTunnels
            .Select(static tunnel => $"{tunnel.Id}.cfargotunnel.com")
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var routeHostnames = routes
            .Where(route => route.DomainName.Equals(zone.Name, StringComparison.OrdinalIgnoreCase))
            .Select(static route => EdgeGatewayRouteValidator.NormalizeHostname(route.Hostname))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var routeRelayHostnames = routes
            .Where(route => route.DomainName.Equals(zone.Name, StringComparison.OrdinalIgnoreCase))
            .Select(route => $"{ResolveRelativeHostname(EdgeGatewayRouteValidator.NormalizeHostname(route.Hostname), zone.Name)}.{gatewayDomainName}")
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var recordsToDelete = records
            .Where(record => IsDnsRecordInRelayNamespace(record, gatewayDomainName) ||
                             IsDnsRecordPointingIntoRelayNamespace(record, gatewayDomainName) ||
                             IsResettableEdgeGatewayDnsRecord(record, routeHostnames, routeRelayHostnames, ownedTunnelDnsTargets))
            .GroupBy(static record => record.Id, StringComparer.OrdinalIgnoreCase)
            .Select(static group => group.First())
            .ToArray();

        foreach (var record in recordsToDelete)
        {
            await cloudflareDnsService.DeleteRecordAsync(apiToken, zone.Id, record.Id, cancellationToken);
        }

        var tunnelRouteHostnames = recordsToDelete
            .Select(static record => (record.Name ?? string.Empty).Trim().TrimEnd('.'))
            .Where(static hostname => !string.IsNullOrWhiteSpace(hostname))
            .Concat(routeHostnames)
            .Append(wildcardHostname)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        foreach (var tunnel in ownedTunnels)
        {
            var configuration = await cloudflareTunnelService.GetConfigurationAsync(apiToken, account.Id, tunnel.Id, cancellationToken);
            var updatedRoutes = RemoveTunnelRoutes(configuration.Routes, tunnelRouteHostnames);
            if (updatedRoutes.Count != configuration.Routes.Count)
            {
                await cloudflareTunnelService.UpdateConfigurationAsync(
                    apiToken,
                    account.Id,
                    tunnel.Id,
                    new CloudflareTunnelConfiguration(updatedRoutes),
                    cancellationToken);
            }

            // A tunnel can carry other entries. Keep it and its connector when any
            // unrelated ingress or nonstandard catch-all remains.
            if (updatedRoutes.Any(route => !string.IsNullOrWhiteSpace(route.Hostname) ||
                                           !route.Service.Equals("http_status:404", StringComparison.OrdinalIgnoreCase)))
                continue;
            var connector = await TryInspectLocalCloudflaredConnectorAsync(cancellationToken);
            if (connector is { IsInstalled: true } && tunnel.Id.Equals(connector.TunnelId, StringComparison.OrdinalIgnoreCase))
            {
                var removed = await commandExecutionService.ExecuteAsync(AiLocalMachine.CreateManagedHost(),
                    WrapShellCommand("sudo -n cloudflared service uninstall"), cancellationToken: cancellationToken);
                if (!removed.IsSuccess)
                    throw new InvalidOperationException("Cloudflare routes were cleaned up, but the owned local cloudflared connector could not be removed. Reset stopped; credentials and local inventory were retained.");
            }
            await cloudflareTunnelService.DeleteTunnelAsync(apiToken, account.Id, tunnel.Id, cancellationToken);
        }
    }

    public async Task<EdgeGatewayRouteEditor> GetEditorAsync(Guid? routeId, CancellationToken cancellationToken = default)
    {
        if (!routeId.HasValue)
        {
            return new EdgeGatewayRouteEditor();
        }

        var route = await store.GetRouteAsync(routeId.Value, cancellationToken);
        return route is null
            ? new EdgeGatewayRouteEditor()
            : new EdgeGatewayRouteEditor
            {
                Id = route.Id,
                VirtualMachineId = route.VirtualMachineId,
                Enabled = route.Enabled,
                DisplayName = route.DisplayName,
                Hostname = route.Hostname,
                DomainName = route.DomainName,
                TargetScheme = route.TargetScheme,
                TargetHost = route.TargetHost,
                TargetPort = route.TargetPort,
                TargetPathPrefix = route.TargetPathPrefix,
                StripPathPrefix = route.StripPathPrefix,
                ForwardPathPrefix = route.ForwardPathPrefix,
                AuthMode = NormalizePublicAuthMode(route.AuthMode),
                UsePublicHostHeader = route.UsePublicHostHeader,
                StripForwardedFor = route.StripForwardedFor,
                UpstreamSourceAddress = route.UpstreamSourceAddress,
                SkipUpstreamTlsVerification = route.SkipUpstreamTlsVerification,
                AllowedUsers = route.AllowedUsers,
                AllowedGroups = route.AllowedGroups,
                AllowLanOnly = route.AllowLanOnly,
                AllowKnownIps = route.AllowKnownIps,
                TemporaryIpApprovalRecipients = route.TemporaryIpApprovalRecipients,
                TemporaryIpApprovalAllowedCountryCodes = route.TemporaryIpApprovalAllowedCountryCodes,
                TemporaryIpApprovalUseNotFoundResponse = route.TemporaryIpApprovalUseNotFoundResponse,
                TemporaryIpApprovalIdleTimeoutMinutes = route.TemporaryIpApprovalIdleTimeoutMinutes,
                TemporaryIpApprovalMaxLifetimeMinutes = route.TemporaryIpApprovalMaxLifetimeMinutes,
                Notes = route.Notes
            };
    }

    public Task<Guid> SaveRouteAsync(EdgeGatewayRouteEditor editor, CancellationToken cancellationToken = default) =>
        SaveRouteCoreAsync(editor, false, cancellationToken);

    private async Task<Guid> SaveRouteCoreAsync(EdgeGatewayRouteEditor editor, bool replaceHostnameMappings, CancellationToken cancellationToken)
    {
        var now = DateTimeOffset.UtcNow;
        var routeId = editor.Id ?? Guid.NewGuid();
        var existing = editor.Id.HasValue ? await store.GetRouteAsync(editor.Id.Value, cancellationToken) : null;
        var domainName = EdgeGatewayRouteValidator.NormalizeDomainName(editor.DomainName);
        var hostname = NormalizeHostnameOrSubdomain(editor.Hostname, domainName);
        var targetPathPrefix = EdgeGatewayRouteValidator.NormalizePathPrefix(editor.TargetPathPrefix);
        if (!replaceHostnameMappings) await EnsureRoutePathIsAvailableAsync(routeId, hostname, targetPathPrefix, cancellationToken);
        var route = new EdgeGatewayRoute(
            routeId,
            editor.Enabled,
            NormalizeRequiredText(editor.DisplayName, "Enter a display name."),
            hostname,
            domainName,
            editor.TargetScheme,
            EdgeGatewayRouteValidator.NormalizeTargetHost(editor.TargetHost),
            EdgeGatewayRouteValidator.NormalizeTargetPort(editor.TargetPort),
            targetPathPrefix,
            NormalizePublicAuthMode(editor.AuthMode),
            editor.UsePublicHostHeader,
            editor.StripForwardedFor,
            editor.AuthMode != EdgeGatewayAuthMode.ApplicationWorkspace && editor.SkipUpstreamTlsVerification,
            NormalizeCsvOrLines(editor.AllowedUsers),
            NormalizeCsvOrLines(editor.AllowedGroups),
            editor.AllowLanOnly,
            NormalizeCsvOrLines(editor.AllowKnownIps),
            NormalizeCsvOrLines(editor.TemporaryIpApprovalRecipients),
            NormalizeCountryCodeTextBlock(editor.TemporaryIpApprovalAllowedCountryCodes),
            editor.TemporaryIpApprovalUseNotFoundResponse,
            NormalizeOptionalMinutes(editor.TemporaryIpApprovalIdleTimeoutMinutes, 1, 1440),
            NormalizeOptionalMinutes(editor.TemporaryIpApprovalMaxLifetimeMinutes, 1, 10080),
            (editor.Notes ?? string.Empty).Trim(),
            existing?.CreatedAt ?? now,
            now,
            existing?.LastTestStatus ?? EdgeGatewayDiagnosticStatus.NotConfigured,
            existing?.LastTestMessage ?? string.Empty,
            editor.UpstreamSourceAddress?.Trim() ?? string.Empty,
            editor.StripPathPrefix,
            editor.ForwardPathPrefix,
            existing?.VirtualMachineId ?? editor.VirtualMachineId);

        if (existing?.VirtualMachineId != null && (existing.TargetHost != route.TargetHost ||
            editor.VirtualMachineId != null && existing.VirtualMachineId != editor.VirtualMachineId))
            throw new InvalidOperationException("Remove this route and publish the new address from Virtualisation.");

        EdgeGatewayRouteValidator.ValidateRoute(route);
        var otherRoutes = await store.ListRoutesAsync(cancellationToken);
        EdgeGatewayRouteValidator.ValidateWorkspaceIsolation(otherRoutes.Where(r => r.Id != route.Id).Append(route).ToArray(), options.LmsForwardAuthPort);
        if (route.Enabled && route.AuthMode == EdgeGatewayAuthMode.Workspace)
        {
            var listeners = System.Net.NetworkInformation.IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners()
                .Where(endpoint => endpoint.Port == route.TargetPort).ToArray();
            if (listeners.Length == 0 || listeners.Any(endpoint => !IPAddress.IsLoopback(endpoint.Address)))
                throw new InvalidOperationException("Bind the running application to loopback only before publishing it to Workspace.");
        }
        if (route.Enabled && route.VirtualMachineId is Guid guest &&
            (guestLease == null || !await guestLease.MatchesAsync(guest, route.TargetHost, cancellationToken)))
            throw new InvalidOperationException("The machine’s address could not be verified. Refresh Virtualisation and check the guest.");
        await store.SaveRouteAsync(route, cancellationToken);
        return route.Id;
    }

    private async Task EnsureRoutePathIsAvailableAsync(
        Guid routeId,
        string hostname,
        string targetPathPrefix,
        CancellationToken cancellationToken)
    {
        var routes = await store.ListRoutesAsync(cancellationToken);
        var duplicate = routes.FirstOrDefault(route =>
            route.Id != routeId &&
            route.Hostname.Equals(hostname, StringComparison.OrdinalIgnoreCase) &&
            EdgeGatewayRouteValidator.NormalizePathPrefix(route.TargetPathPrefix)
                .Equals(targetPathPrefix, StringComparison.OrdinalIgnoreCase));

        if (duplicate is not null)
        {
            var path = string.IsNullOrWhiteSpace(targetPathPrefix) ? "/" : targetPathPrefix;
            throw new InvalidOperationException($"An Edge Gateway route already exists for {hostname}{path}.");
        }
    }

    public async Task RefreshZoneDirectoryAsync(CancellationToken cancellationToken)
    {
        var settings = await cloudflareExposureStore.GetSettingsAsync(AiLocalMachine.ManagedHostId, cancellationToken);
        if (zoneDirectory == null || zoneReader == null || string.IsNullOrWhiteSpace(settings?.ApiTokenSecretReference)) return;
        var token = await ResolveSavedCloudflareTokenAsync(cancellationToken);
        await zoneDirectory.ReadAsync(token, zoneReader, cancellationToken);
    }

    public async Task<EdgeGatewayCloudflareStatus> GetCloudflareStatusAsync(CancellationToken cancellationToken) =>
        await BuildCloudflareStatusAsync(await GetGatewaySettingsAsync(cancellationToken),
            TryInspectLocalCloudflaredConnectorAsync(cancellationToken), cancellationToken);

    private async Task<EdgeGatewayCloudflareStatus> BuildCloudflareStatusAsync(
        EdgeGatewaySettings settings,
        Task<CloudflaredConnectorStatus?> connectorStatusTask,
        CancellationToken cancellationToken)
    {
        try
        {
            var apiToken = string.Empty;
            EdgeZoneSnapshot? cached = null;
            if (zoneDirectory != null && zoneReader != null)
            {
                apiToken = await ResolveSavedCloudflareTokenAsync(cancellationToken);
                cached = await zoneDirectory.ReadAsync(apiToken, zoneReader, cancellationToken);
            }
            var validation = cached?.Validation ??
                await exposedServiceManager.ValidateTokenAsync(AiLocalMachine.ManagedHostId, null, cancellationToken);
            if (validation.Zones.Count == 0)
            {
                return new EdgeGatewayCloudflareStatus(
                    validation.HasSavedToken,
                    false,
                    validation.HasSavedToken
                        ? "The saved Cloudflare token validated but did not return any zones. Check the token zone scope."
                        : "No saved Cloudflare token is registered yet. Validate a token in Edge Gateway Setup first.",
                    []);
            }

            if (cached == null && validation.HasSavedToken)
                apiToken = await ResolveSavedCloudflareTokenAsync(cancellationToken);
            var connectorStatus = await connectorStatusTask;
            var domainTasks = validation.Zones
                .OrderBy(static zone => zone.Name, StringComparer.OrdinalIgnoreCase)
                .Select(zone => BuildCloudflareDomainOptionAsync(zone, validation.Accounts, apiToken, settings, connectorStatus, cancellationToken))
                .ToArray();
            var domains = await Task.WhenAll(domainTasks);

            return new EdgeGatewayCloudflareStatus(
                validation.HasSavedToken,
                true,
                cached is null ? "Cloudflare domains loaded from the saved Edge Gateway token." :
                    cached.Stale ? $"Cloudflare refresh failed. Showing zones last checked {cached.CheckedUtc:u}. Retrying within an hour." :
                    $"Cloudflare zones last checked {cached.CheckedUtc:u}. Refreshed daily.",
                domains);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception exception)
        {
            var message = exception.Message.Contains("Cloudflare API token", StringComparison.OrdinalIgnoreCase)
                ? "No saved Cloudflare token is registered yet. Validate a token in Edge Gateway Setup first."
                : $"Cloudflare domains could not be loaded: {exception.Message}";
            return new EdgeGatewayCloudflareStatus(false, false, message, []);
        }
    }

    private async Task<EdgeGatewayRuntimeStatus> BuildRuntimeStatusAsync(
        Task<CloudflaredConnectorStatus?> connectorStatusTask,
        CancellationToken cancellationToken)
    {
        var caddyStatusTask = BuildCaddyRuntimeStatusAsync(cancellationToken);
        var cloudflaredStatusTask = BuildCloudflaredRuntimeStatusAsync(connectorStatusTask);

        await Task.WhenAll(caddyStatusTask, cloudflaredStatusTask);
        var caddyStatus = await caddyStatusTask;
        var cloudflaredStatus = await cloudflaredStatusTask;
        var canAttemptPublish = caddyStatus.Status != EdgeGatewayDiagnosticStatus.Broken &&
                                cloudflaredStatus.Status != EdgeGatewayDiagnosticStatus.Broken;
        var summary = caddyStatus.Status == EdgeGatewayDiagnosticStatus.Good &&
                      cloudflaredStatus.Status == EdgeGatewayDiagnosticStatus.Good
            ? "Caddy and cloudflared are ready for Edge Gateway traffic."
            : "Relay setup or publish will try to prepare missing local edge services.";

        return new EdgeGatewayRuntimeStatus(caddyStatus, cloudflaredStatus, canAttemptPublish, summary);
    }

    private async Task<EdgeGatewayRuntimeComponentStatus> BuildCaddyRuntimeStatusAsync(CancellationToken cancellationToken)
    {
        try
        {
            var caddy = await caddyIntegrationService.GetDashboardAsync(cancellationToken);
            if (!caddy.IsInstalled)
            {
                return new EdgeGatewayRuntimeComponentStatus(
                    EdgeGatewayDiagnosticStatus.NotConfigured,
                    "Caddy",
                    "Caddy is not installed yet. Edge Gateway setup will install and start it before publishing.");
            }

            if (!caddy.IsConfigurationValid)
            {
                return new EdgeGatewayRuntimeComponentStatus(
                    EdgeGatewayDiagnosticStatus.Broken,
                    "Caddy",
                    $"Caddy is installed, but its current configuration does not validate: {caddy.ValidationSummary}");
            }

            if (!caddy.IsServiceActive)
            {
                return new EdgeGatewayRuntimeComponentStatus(
                    EdgeGatewayDiagnosticStatus.Warning,
                    "Caddy",
                    "Caddy is installed but not running. Edge Gateway setup will restart it before publishing.");
            }

            return new EdgeGatewayRuntimeComponentStatus(
                EdgeGatewayDiagnosticStatus.Good,
                "Caddy",
                string.IsNullOrWhiteSpace(caddy.InstalledVersion)
                    ? "Caddy is installed, running, and its configuration validates."
                    : $"Caddy {caddy.InstalledVersion} is installed, running, and its configuration validates.");
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception exception)
        {
            return new EdgeGatewayRuntimeComponentStatus(
                EdgeGatewayDiagnosticStatus.Broken,
                "Caddy",
                $"Caddy status could not be checked: {exception.Message}");
        }
    }

    private static async Task<EdgeGatewayRuntimeComponentStatus> BuildCloudflaredRuntimeStatusAsync(
        Task<CloudflaredConnectorStatus?> connectorStatusTask)
    {
        var connectorStatus = await connectorStatusTask;
        if (connectorStatus is null or { IsBinaryInstalled: false })
        {
            return new EdgeGatewayRuntimeComponentStatus(
                EdgeGatewayDiagnosticStatus.NotConfigured,
                "cloudflared",
                "cloudflared is not installed as a local connector yet. Relay setup will install it for the selected tunnel.");
        }

        if (!connectorStatus.IsInstalled)
        {
            return new EdgeGatewayRuntimeComponentStatus(
                EdgeGatewayDiagnosticStatus.Warning,
                "cloudflared",
                "cloudflared is installed, but no connector service is attached yet. Set up a relay to attach and start it.");
        }

        if (!connectorStatus.IsRunning)
        {
            return new EdgeGatewayRuntimeComponentStatus(
                EdgeGatewayDiagnosticStatus.Warning,
                "cloudflared",
                string.IsNullOrWhiteSpace(connectorStatus.TunnelId)
                    ? "cloudflared is installed but not running."
                    : $"cloudflared is installed for tunnel {connectorStatus.TunnelId}, but the service is not running.");
        }

        return new EdgeGatewayRuntimeComponentStatus(
            EdgeGatewayDiagnosticStatus.Good,
            "cloudflared",
            string.IsNullOrWhiteSpace(connectorStatus.TunnelId)
                ? "cloudflared is installed and running."
                : $"cloudflared is installed and running for tunnel {connectorStatus.TunnelId}.");
    }

    private async Task<EdgeGatewayCloudflareDomainOption> BuildCloudflareDomainOptionAsync(
        CloudflareZone zone,
        IReadOnlyList<CloudflareAccount> accounts,
        string apiToken,
        EdgeGatewaySettings settings,
        CloudflaredConnectorStatus? connectorStatus,
        CancellationToken cancellationToken)
    {
        var gatewayDomainName = BuildGatewayDomainName(zone.Name, settings.GatewaySubdomain);
        var relayDnsTarget = string.Empty;
        var relayDnsRecordId = string.Empty;
        var relayUsesCloudflareTunnel = false;
        var relayTunnelId = string.Empty;
        var relayTunnelName = string.Empty;
        var relayOwnedByThisLms = false;
        var relayOwnershipSummary = string.Empty;
        if (!string.IsNullOrWhiteSpace(apiToken))
        {
            try
            {
                var records = await cloudflareDnsService.ListRecordsAsync(apiToken, zone.Id, cancellationToken);
                var relayRecord = records.FirstOrDefault(record => IsWildcardRecordForDomain(record, gatewayDomainName));
                relayDnsRecordId = relayRecord?.Id ?? string.Empty;
                relayDnsTarget = relayRecord?.Content?.Trim() ?? string.Empty;
                relayUsesCloudflareTunnel = relayRecord is not null &&
                                            relayRecord.Type.Equals("CNAME", StringComparison.OrdinalIgnoreCase) &&
                                            relayDnsTarget.EndsWith(".cfargotunnel.com", StringComparison.OrdinalIgnoreCase);
                if (relayUsesCloudflareTunnel)
                {
                    relayTunnelId = TryExtractTunnelIdFromDnsTarget(relayDnsTarget) ?? string.Empty;
                    var account = ResolveCloudflareAccount(accounts, zone);
                    if (account is null)
                    {
                        relayOwnershipSummary = "Cloudflare did not return the account that owns this zone.";
                    }
                    else if (string.IsNullOrWhiteSpace(relayTunnelId))
                    {
                        relayOwnershipSummary = $"*.{gatewayDomainName} points at a Cloudflare Tunnel target, but the tunnel ID could not be read.";
                    }
                    else
                    {
                        var tunnels = await cloudflareTunnelService.ListTunnelsAsync(apiToken, account.Id, cancellationToken);
                        var relayTunnel = tunnels.FirstOrDefault(tunnel =>
                            !tunnel.IsDeleted &&
                            tunnel.Id.Equals(relayTunnelId, StringComparison.OrdinalIgnoreCase));
                        relayTunnelName = relayTunnel?.Name ?? string.Empty;
                        relayOwnedByThisLms = IsRelayTunnelOwnedByThisLms(relayTunnel, gatewayDomainName, settings.TunnelInstanceId, connectorStatus);
                        relayOwnershipSummary = relayTunnel is null
                            ? $"Cloudflare Tunnel {relayTunnelId} was not returned by this account."
                            : relayOwnedByThisLms
                                ? IsLocalConnectorTunnel(relayTunnel, connectorStatus)
                                    ? $"Owned by this LMS host via the local cloudflared connector tunnel {relayTunnel.Name}."
                                    : $"Owned by this LMS instance via tunnel {relayTunnel.Name}."
                                : $"Points at Cloudflare Tunnel {relayTunnel.Name}. LMS could not match this relay to its instance identity or the active local connector.";
                    }
                }
                else if (relayRecord is not null)
                {
                    relayOwnershipSummary = $"*.{gatewayDomainName} exists but does not point at a Cloudflare Tunnel target.";
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch
            {
                relayDnsTarget = string.Empty;
                relayUsesCloudflareTunnel = false;
                relayTunnelId = string.Empty;
                relayTunnelName = string.Empty;
                relayOwnedByThisLms = false;
                relayOwnershipSummary = "LMS could not inspect relay ownership for this zone.";
            }
        }

        return new EdgeGatewayCloudflareDomainOption(
            zone.Id,
            zone.Name,
            gatewayDomainName,
            zone.AccountId,
            string.IsNullOrWhiteSpace(zone.AccountName)
                ? accounts.FirstOrDefault(account => account.Id == zone.AccountId)?.Name ?? string.Empty
                : zone.AccountName,
            zone.Status,
            zone.Paused,
            false,
            !string.IsNullOrWhiteSpace(relayDnsTarget),
            relayDnsTarget,
            relayUsesCloudflareTunnel,
            relayTunnelId,
            relayTunnelName,
            relayOwnedByThisLms,
            relayOwnershipSummary) { RelayDnsRecordId = relayDnsRecordId };
    }

    public async Task<EdgeGatewayCloudflareSetupResult> ProvisionCloudflareDomainAsync(
        string domainName,
        bool replaceExistingDnsRecord,
        CancellationToken cancellationToken = default)
    {
        var normalizedDomain = EdgeGatewayRouteValidator.NormalizeDomainName(domainName);
        var gatewaySettings = await GetGatewaySettingsAsync(cancellationToken);
        var gatewaySubdomain = gatewaySettings.GatewaySubdomain;
        var steps = new List<string>();
        var warnings = new List<string>();
        var apiToken = await ResolveSavedCloudflareTokenAsync(cancellationToken);
        var validation = await exposedServiceManager.ValidateTokenAsync(AiLocalMachine.ManagedHostId, null, cancellationToken);
        var zone = validation.Zones.FirstOrDefault(zone =>
            zone.Name.Equals(normalizedDomain, StringComparison.OrdinalIgnoreCase));
        if (zone is null)
        {
            throw new InvalidOperationException($"The saved Cloudflare token cannot manage {normalizedDomain}.");
        }

        var account = ResolveCloudflareAccount(validation.Accounts, zone);
        if (account is null)
        {
            throw new InvalidOperationException($"Cloudflare did not return an account that owns {normalizedDomain}.");
        }

        steps.Add($"Cloudflare zone found: {normalizedDomain} in {account.Name}.");

        gatewaySettings = await SelectAvailableRelayNamespaceAsync(apiToken, validation, zone, gatewaySettings, steps, cancellationToken);
        gatewaySubdomain = gatewaySettings.GatewaySubdomain;
        var gatewayDomainName = BuildGatewayDomainName(normalizedDomain, gatewaySubdomain);
        steps.Add($"Edge Gateway namespace: {gatewayDomainName}.");

        var wildcardHostname = $"*.{gatewayDomainName}";
        var caddyServiceUrl = ResolveCaddyServiceUrl();
        var caddyReady = await EnsureCaddyReadyForPublishingAsync(steps, warnings, cancellationToken);
        if (!caddyReady.Succeeded)
        {
            return new EdgeGatewayCloudflareSetupResult(
                false,
                false,
                false,
                normalizedDomain,
                gatewayDomainName,
                string.Empty,
                string.Empty,
                string.Empty,
                wildcardHostname,
                caddyServiceUrl,
                caddyReady.Summary,
                steps,
                warnings,
                string.Empty);
        }

        var existingRecords = await cloudflareDnsService.ListRecordsAsync(apiToken, zone.Id, cancellationToken);
        var existingWildcardRecord = existingRecords.FirstOrDefault(record => IsWildcardRecordForDomain(record, gatewayDomainName));
        var tunnels = await cloudflareTunnelService.ListTunnelsAsync(apiToken, account.Id, cancellationToken);
        var connectorStatus = await TryInspectLocalCloudflaredConnectorAsync(cancellationToken);
        if (existingRecords.Any(record => IsDnsRecordInRelayNamespace(record, gatewayDomainName)) &&
            (existingWildcardRecord is null || !existingWildcardRecord.Type.Equals("CNAME", StringComparison.OrdinalIgnoreCase) ||
             !IsRelayTunnelOwnedByThisLms(tunnels.FirstOrDefault(item => item.Id.Equals(
                 TryExtractTunnelIdFromDnsTarget(existingWildcardRecord.Content), StringComparison.OrdinalIgnoreCase)),
                 gatewayDomainName, gatewaySettings.TunnelInstanceId, connectorStatus)))
            throw new InvalidOperationException($"{wildcardHostname} became occupied during setup. Its DNS and tunnel were preserved. Run setup again to select another unused name.");
        var tunnelBaseName = BuildEdgeTunnelBaseName(gatewayDomainName, gatewaySettings.TunnelInstanceId);
        var tunnelName = BuildUniqueEdgeTunnelName(tunnelBaseName, tunnels);
        var connectorTunnel = ResolveConnectorTunnel(tunnels, connectorStatus);
        var tunnel = ResolveDesiredEdgeGatewayTunnel(tunnels, connectorTunnel, tunnelBaseName);
        if (tunnel is not null)
        {
            steps.Add(IsLocalConnectorTunnel(tunnel, connectorStatus)
                ? connectorStatus?.IsRunning == true
                    ? $"Local cloudflared already uses the LMS Edge Gateway tunnel {tunnel.Name}."
                    : $"Local cloudflared already uses the LMS Edge Gateway tunnel {tunnel.Name}, but the service is not active."
                : $"Reused Cloudflare Tunnel {tunnel.Name} for this LMS relay namespace.");
        }

        if (tunnel is null)
        {
            tunnel = await cloudflareTunnelService.CreateTunnelAsync(apiToken, account.Id, tunnelName, cancellationToken);
            steps.Add($"Created Cloudflare Tunnel {tunnel.Name}.");
        }

        var replaceExistingConnector = ShouldReplaceLocalCloudflaredConnector(connectorStatus, tunnel.Id);
        if (replaceExistingConnector)
        {
            steps.Add(BuildCloudflaredReplacementStep(connectorStatus, tunnel.Name));
        }

        var dnsTarget = $"{tunnel.Id}.cfargotunnel.com";
        if (existingWildcardRecord is null)
        {
            await cloudflareDnsService.CreateRecordAsync(
                apiToken,
                zone.Id,
                new CloudflareDnsRecord(
                    string.Empty,
                    zone.Id,
                    wildcardHostname,
                    "CNAME",
                    dnsTarget,
                    true,
                    1,
                    cloudflareOptions.ManagedRecordComment,
                    null),
                cancellationToken);
            steps.Add($"Created proxied wildcard DNS record {wildcardHostname} -> {dnsTarget}.");
        }
        else if (IsSameDnsTarget(existingWildcardRecord, dnsTarget))
        {
            steps.Add($"Wildcard DNS record already points at {dnsTarget}.");
        }
        else if (!replaceExistingDnsRecord)
        {
            return new EdgeGatewayCloudflareSetupResult(
                false,
                true,
                false,
                normalizedDomain,
                gatewayDomainName,
                tunnel.Id,
                tunnel.Name,
                dnsTarget,
                wildcardHostname,
                caddyServiceUrl,
                $"Wildcard DNS already exists for {gatewayDomainName} and points at {existingWildcardRecord.Content}. Confirm replacement to point it at the LMS Edge Gateway tunnel.",
                steps,
                [$"Existing wildcard DNS record: {existingWildcardRecord.Type} {existingWildcardRecord.Name} -> {existingWildcardRecord.Content}."],
                string.Empty);
        }
        else
        {
            await cloudflareDnsService.DeleteRecordAsync(apiToken, zone.Id, existingWildcardRecord.Id, cancellationToken);
            await cloudflareDnsService.CreateRecordAsync(
                apiToken,
                zone.Id,
                new CloudflareDnsRecord(
                    string.Empty,
                    zone.Id,
                    wildcardHostname,
                    "CNAME",
                    dnsTarget,
                    true,
                    1,
                    cloudflareOptions.ManagedRecordComment,
                    null),
                cancellationToken);
            steps.Add($"Replaced wildcard DNS record with {wildcardHostname} -> {dnsTarget}.");
        }

        var configuration = await cloudflareTunnelService.GetConfigurationAsync(apiToken, account.Id, tunnel.Id, cancellationToken);
        await UpdateTunnelConfigurationIfChangedAsync(
            apiToken,
            account.Id,
            tunnel.Id,
            configuration,
            new CloudflareTunnelConfiguration(MergeWildcardTunnelRoute(configuration.Routes, wildcardHostname, caddyServiceUrl)),
            cancellationToken);
        steps.Add($"Configured tunnel ingress {wildcardHostname} -> {caddyServiceUrl}.");

        var connectorResult = await EnsureLocalCloudflaredConnectorAsync(
            apiToken,
            account.Id,
            tunnel.Id,
            tunnel.Name,
            connectorStatus,
            replaceExistingConnector,
            cancellationToken);
        if (!connectorResult.Succeeded)
        {
            warnings.Add(connectorResult.Summary);
        }

        return new EdgeGatewayCloudflareSetupResult(
            connectorResult.Succeeded,
            false,
            connectorResult.Succeeded,
            normalizedDomain,
            gatewayDomainName,
            tunnel.Id,
            tunnel.Name,
            dnsTarget,
            wildcardHostname,
            caddyServiceUrl,
            connectorResult.Succeeded
                ? $"Cloudflare tunnel, scoped wildcard DNS, ingress, and local connector are configured for {gatewayDomainName}."
                : $"Cloudflare tunnel, scoped wildcard DNS, and ingress are configured for {gatewayDomainName}. The local cloudflared connector still needs attention.",
            steps,
            warnings,
            connectorResult.Summary);
    }

    public Task<EdgeGatewayCloudflareRelayRemovalResult> RemoveCloudflareDomainRelayAsync(
        string domainName, bool confirmed, CancellationToken cancellationToken = default) =>
        RemoveCloudflareDomainRelayCoreAsync(domainName, confirmed, null, cancellationToken);

    public Task<EdgeGatewayCloudflareRelayRemovalResult> CleanupCloudflareDomainRelayAsync(
        EdgeGatewayCloudflareRelayCleanupRequest request, CancellationToken cancellationToken = default) =>
        RemoveCloudflareDomainRelayCoreAsync(request.DomainName, true, request, cancellationToken);

    private async Task<EdgeGatewayCloudflareRelayRemovalResult> RemoveCloudflareDomainRelayCoreAsync(
        string domainName, bool confirmed, EdgeGatewayCloudflareRelayCleanupRequest? cleanup,
        CancellationToken cancellationToken)
    {
        var normalizedDomain = EdgeGatewayRouteValidator.NormalizeDomainName(domainName);
        var gatewaySettings = await GetGatewaySettingsAsync(cancellationToken);
        var gatewaySubdomain = gatewaySettings.GatewaySubdomain;
        var gatewayDomainName = cleanup is null ? BuildGatewayDomainName(normalizedDomain, gatewaySubdomain)
            : EdgeGatewayRouteValidator.NormalizeDomainName(cleanup.GatewayDomainName);
        if (!gatewayDomainName.Equals(normalizedDomain, StringComparison.OrdinalIgnoreCase) &&
            !gatewayDomainName.EndsWith("." + normalizedDomain, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Relay cleanup must name a namespace inside the selected zone.");
        var wildcardHostname = $"*.{gatewayDomainName}";
        var steps = new List<string>();
        var warnings = new List<string>();
        if (!confirmed)
        {
            return new EdgeGatewayCloudflareRelayRemovalResult(
                false,
                true,
                normalizedDomain,
                gatewayDomainName,
                wildcardHostname,
                $"Confirm removal before deleting the Edge Gateway relay for {gatewayDomainName}.",
                steps,
                warnings);
        }

        var apiToken = await ResolveSavedCloudflareTokenAsync(cancellationToken);
        var validation = await exposedServiceManager.ValidateTokenAsync(AiLocalMachine.ManagedHostId, null, cancellationToken);
        var zone = ResolveCleanupZone(validation.Zones, normalizedDomain);

        var account = ResolveCloudflareAccount(validation.Accounts, zone);
        if (account is null)
        {
            throw new InvalidOperationException($"Cloudflare did not return an account that owns {normalizedDomain}.");
        }

        var records = await cloudflareDnsService.ListRecordsAsync(apiToken, zone.Id, cancellationToken);
        var relayRecord = records.FirstOrDefault(record => IsWildcardRecordForDomain(record, gatewayDomainName));
        var tunnelId = TryExtractTunnelIdFromDnsTarget(relayRecord?.Content);
        if (relayRecord is null)
        {
            steps.Add($"No scoped wildcard DNS record was found for {wildcardHostname}.");
            return new EdgeGatewayCloudflareRelayRemovalResult(
                true,
                false,
                normalizedDomain,
                gatewayDomainName,
                wildcardHostname,
                $"No Edge Gateway relay DNS record exists for {gatewayDomainName}.",
                steps,
                warnings);
        }

        if (cleanup is not null &&
            (cleanup.ExpectedRecordId != relayRecord.Id ||
             !cleanup.ExpectedDnsTarget.Equals(relayRecord.Content, StringComparison.OrdinalIgnoreCase)))
            throw new InvalidOperationException("The relay DNS record changed after the dialog opened. Refresh and review it again; nothing was deleted.");
        if (cleanup is { AllowUnverifiedOwnership: true } &&
            !wildcardHostname.Equals(cleanup.ConfirmedWildcardHostname.Trim(), StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException($"Type {wildcardHostname} to confirm cleanup of this exact relay.");

        var tunnels = await cloudflareTunnelService.ListTunnelsAsync(apiToken, account.Id, cancellationToken);
        var tunnel = string.IsNullOrWhiteSpace(tunnelId)
            ? null
            : tunnels.FirstOrDefault(item => item.Id.Equals(tunnelId, StringComparison.OrdinalIgnoreCase));
        var connectorStatus = await TryInspectLocalCloudflaredConnectorAsync(cancellationToken);
        if (!IsRelayTunnelOwnedByThisLms(tunnel, gatewayDomainName, gatewaySettings.TunnelInstanceId, connectorStatus) &&
            cleanup is not { AllowUnverifiedOwnership: true })
            throw new InvalidOperationException($"LMS did not remove {wildcardHostname}: ownership is unverified. Use the explicit cleanup option in Delete relay to remove this exact wildcard.");

        if (tunnel is null)
        {
            warnings.Add("LMS could not remove tunnel ingress because the relay tunnel could not be identified from the DNS record.");
        }
        else
        {
            var configuration = await cloudflareTunnelService.GetConfigurationAsync(apiToken, account.Id, tunnel.Id, cancellationToken);
            var updatedRoutes = RemoveWildcardTunnelRoute(configuration.Routes, wildcardHostname);
            if (updatedRoutes.Count == configuration.Routes.Count)
            {
                steps.Add($"No tunnel ingress matched {wildcardHostname}.");
            }
            else
            {
                await cloudflareTunnelService.UpdateConfigurationAsync(
                    apiToken,
                    account.Id,
                    tunnel.Id,
                    new CloudflareTunnelConfiguration(updatedRoutes),
                    cancellationToken);
                steps.Add($"Removed tunnel ingress for {wildcardHostname} from {tunnel.Name}.");
            }
        }

        // Read/update ingress before deleting DNS so permission failures leave the record retryable.
        var latestRecords = await cloudflareDnsService.ListRecordsAsync(apiToken, zone.Id, cancellationToken);
        var latestRecord = latestRecords.FirstOrDefault(record => record.Id == relayRecord.Id);
        if (latestRecord is not null)
        {
            if (latestRecord != relayRecord)
                throw new InvalidOperationException("The relay DNS record changed during cleanup. Its DNS record was preserved; refresh and review again.");
            await cloudflareDnsService.DeleteRecordAsync(apiToken, zone.Id, relayRecord.Id, cancellationToken);
            steps.Add($"Deleted scoped wildcard DNS record {relayRecord.Name} -> {relayRecord.Content}.");
        }

        return new EdgeGatewayCloudflareRelayRemovalResult(
            true,
            false,
            normalizedDomain,
            gatewayDomainName,
            wildcardHostname,
            $"Removed the Edge Gateway relay for {gatewayDomainName}. Existing app routes under this domain may stop resolving until a relay is set up again.",
            steps,
            warnings);
    }

    public Task<EdgeGatewayCloudflareRouteSetupResult> ProvisionCloudflareRouteAsync(
        Guid routeId, bool replaceExistingDnsRecord, CancellationToken cancellationToken = default) =>
        ProvisionCloudflareRouteCoreAsync(routeId, replaceExistingDnsRecord, null, cancellationToken);

    private async Task<EdgeGatewayCloudflareRouteSetupResult> ProvisionCloudflareRouteCoreAsync(
        Guid routeId, bool replaceExistingDnsRecord, IReadOnlyList<CloudflareDnsRecord>? reviewedAddressRecords,
        CancellationToken cancellationToken)
    {
        var route = await store.GetRouteAsync(routeId, cancellationToken)
            ?? throw new InvalidOperationException("The Edge Gateway route no longer exists.");
        EdgeGatewayRouteValidator.ValidateRoute(route);

        var normalizedDomain = EdgeGatewayRouteValidator.NormalizeDomainName(route.DomainName);
        var gatewaySettings = await GetGatewaySettingsAsync(cancellationToken);
        var gatewaySubdomain = gatewaySettings.GatewaySubdomain;
        var normalizedHostname = EdgeGatewayRouteValidator.NormalizeHostname(route.Hostname);
        var relativeHostname = ResolveRelativeHostname(normalizedHostname, normalizedDomain);
        var gatewayDomainName = BuildGatewayDomainName(normalizedDomain, gatewaySubdomain);
        var relayHostname = $"{relativeHostname}.{gatewayDomainName}";
        var steps = new List<string>();
        var warnings = new List<string>();

        var caddyReady = await EnsureCaddyReadyForPublishingAsync(steps, warnings, cancellationToken);
        if (!caddyReady.Succeeded)
        {
            return new EdgeGatewayCloudflareRouteSetupResult(
                false,
                false,
                route.Id,
                normalizedHostname,
                relayHostname,
                string.Empty,
                string.Empty,
                caddyReady.Summary,
                steps,
                warnings);
        }

        var apiToken = await ResolveSavedCloudflareTokenAsync(cancellationToken);
        var validation = await exposedServiceManager.ValidateTokenAsync(AiLocalMachine.ManagedHostId, null, cancellationToken);
        var zone = validation.Zones.FirstOrDefault(zone =>
            zone.Name.Equals(normalizedDomain, StringComparison.OrdinalIgnoreCase));
        if (zone is null)
        {
            throw new InvalidOperationException($"The saved Cloudflare token cannot manage {normalizedDomain}.");
        }

        var account = ResolveCloudflareAccount(validation.Accounts, zone);
        if (account is null)
        {
            throw new InvalidOperationException($"Cloudflare did not return an account that owns {normalizedDomain}.");
        }

        var gatewaySetup = await EnsureGatewayTunnelAsync(
            apiToken,
            account,
            zone,
            normalizedDomain,
            gatewaySubdomain,
            gatewaySettings.TunnelInstanceId,
            replaceExistingDnsRecord: false,
            installConnector: true,
            cancellationToken);
        steps.AddRange(gatewaySetup.Steps);
        warnings.AddRange(gatewaySetup.Warnings);

        if (gatewaySetup.RequiresDnsReplacement)
        {
            return new EdgeGatewayCloudflareRouteSetupResult(
                false,
                true,
                route.Id,
                normalizedHostname,
                relayHostname,
                gatewaySetup.DnsTarget,
                gatewaySetup.Tunnel.Name,
                gatewaySetup.Summary,
                steps,
                warnings);
        }

        if (!gatewaySetup.Success)
        {
            return new EdgeGatewayCloudflareRouteSetupResult(
                false,
                false,
                route.Id,
                normalizedHostname,
                relayHostname,
                gatewaySetup.DnsTarget,
                gatewaySetup.Tunnel.Name,
                gatewaySetup.Summary,
                steps,
                warnings);
        }

        var existingRecords = await cloudflareDnsService.ListRecordsAsync(apiToken, zone.Id, cancellationToken);
        var routeRecords = existingRecords.Where(record => IsRouteAddressRecord(record, normalizedHostname)).ToArray();
        if (reviewedAddressRecords is not null &&
            JsonSerializer.Serialize(routeRecords.OrderBy(record => record.Id, StringComparer.Ordinal)) !=
            JsonSerializer.Serialize(reviewedAddressRecords.OrderBy(record => record.Id, StringComparer.Ordinal)))
            throw new InvalidOperationException("The hostname's DNS changed during publishing. Its address records were preserved; review the mapping again.");
        var alreadyCorrect = routeRecords.Length == 1 && IsSameDnsTarget(routeRecords[0], relayHostname);
        if (routeRecords.Length > 0 && !alreadyCorrect && !replaceExistingDnsRecord)
            return new(false, true, route.Id, normalizedHostname, relayHostname, gatewaySetup.DnsTarget, gatewaySetup.Tunnel.Name,
                $"{normalizedHostname} already exists. Confirm overwriting its address mappings to route it through {relayHostname}.", steps,
                routeRecords.Select(record => $"{record.Type} {record.Name} → {record.Content}").ToArray());
        if (alreadyCorrect)
        {
            var record = routeRecords[0];
            if (!record.Proxied) await cloudflareDnsService.UpdateRecordAsync(apiToken, zone.Id, record with { Proxied = true, Ttl = 1 }, cancellationToken);
            steps.Add($"Route DNS uses {relayHostname} with Cloudflare proxying enabled.");
        }
        else if (routeRecords.Length == 1 && routeRecords[0].Type.Equals("CNAME", StringComparison.OrdinalIgnoreCase))
        {
            await cloudflareDnsService.UpdateRecordAsync(apiToken, zone.Id,
                routeRecords[0] with { Content = relayHostname, Proxied = true, Ttl = 1, Comment = cloudflareOptions.ManagedRecordComment }, cancellationToken);
            steps.Add($"Updated proxied route DNS {normalizedHostname} → {relayHostname}.");
        }
        else
        {
            var removed = new List<CloudflareDnsRecord>();
            try
            {
                foreach (var record in routeRecords)
                {
                    await cloudflareDnsService.DeleteRecordAsync(apiToken, zone.Id, record.Id, cancellationToken);
                    removed.Add(record);
                }
                await cloudflareDnsService.CreateRecordAsync(apiToken, zone.Id,
                    new CloudflareDnsRecord(string.Empty, zone.Id, normalizedHostname, "CNAME", relayHostname, true, 1, cloudflareOptions.ManagedRecordComment, null), cancellationToken);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                var restoreErrors = new List<string>();
                foreach (var record in removed)
                {
                    try { await cloudflareDnsService.CreateRecordAsync(apiToken, zone.Id, record with { Id = string.Empty }, CancellationToken.None); }
                    catch (Exception restoreException) { restoreErrors.Add(restoreException.Message); }
                }
                var recovery = restoreErrors.Count == 0 ? "Previous address records were preserved or restored."
                    : "Some previous DNS records could not be restored: " + string.Join("; ", restoreErrors);
                throw new InvalidOperationException($"Could not replace DNS for {normalizedHostname}. {recovery} {exception.Message}", exception);
            }
            steps.Add($"Configured proxied route DNS {normalizedHostname} → {relayHostname}.");
        }

        var configuration = await cloudflareTunnelService.GetConfigurationAsync(
            apiToken,
            account.Id,
            gatewaySetup.Tunnel.Id,
            cancellationToken);
        await UpdateTunnelConfigurationIfChangedAsync(
            apiToken,
            account.Id,
            gatewaySetup.Tunnel.Id,
            configuration,
            new CloudflareTunnelConfiguration(MergeHostnameTunnelRoute(configuration.Routes, normalizedHostname, ResolveCaddyServiceUrl())),
            cancellationToken);
        steps.Add($"Configured tunnel ingress {normalizedHostname} -> {ResolveCaddyServiceUrl()}.");

        var caddyApplyResult = await ApplyCaddyConfigurationAsync(cancellationToken);
        if (caddyApplyResult.Success)
        {
            steps.Add("Applied generated Caddy configuration for the route.");
        }
        else
        {
            warnings.Add($"Cloudflare was updated, but Caddy config was not applied: {caddyApplyResult.Summary}");
            return new EdgeGatewayCloudflareRouteSetupResult(
                false,
                false,
                route.Id,
                normalizedHostname,
                relayHostname,
                gatewaySetup.DnsTarget,
                gatewaySetup.Tunnel.Name,
                $"Cloudflare was updated, but Caddy did not reload: {caddyApplyResult.Summary}",
                steps,
                warnings);
        }

        return new EdgeGatewayCloudflareRouteSetupResult(
            true,
            false,
            route.Id,
            normalizedHostname,
            relayHostname,
            gatewaySetup.DnsTarget,
            gatewaySetup.Tunnel.Name,
            $"{normalizedHostname} now points through {relayHostname} to the LMS Edge Gateway tunnel.",
            steps,
            warnings);
    }

    public Task<EdgeGatewayRemoteLmsRelaySetupResult> ProvisionRemoteLmsRelayAsync(string domainName, string hostname, CancellationToken cancellationToken = default) =>
        ProvisionRelayHostnameAsync(domainName, hostname, false, cancellationToken);

    public Task<EdgeGatewayRemoteLmsRelaySetupResult> ProvisionPortalBrowserNamespaceAsync(string domainName, CancellationToken cancellationToken = default) =>
        ProvisionRelayHostnameAsync(domainName, "*." + EdgeGatewayRouteValidator.NormalizeDomainName(domainName), true, cancellationToken);

    private async Task<EdgeGatewayRemoteLmsRelaySetupResult> ProvisionRelayHostnameAsync(string domainName, string hostname, bool wildcard, CancellationToken cancellationToken)
    {
        var normalizedDomain = EdgeGatewayRouteValidator.NormalizeDomainName(domainName);
        var normalizedHostname = wildcard ? "*." + normalizedDomain : EdgeGatewayRouteValidator.NormalizeHostname(hostname);
        if (!wildcard) _ = ResolveRelativeHostname(normalizedHostname, normalizedDomain);
        var gatewaySettings = await GetGatewaySettingsAsync(cancellationToken);
        var gatewaySubdomain = gatewaySettings.GatewaySubdomain;
        var steps = new List<string>();
        var warnings = new List<string>();
        var apiToken = await ResolveSavedCloudflareTokenAsync(cancellationToken);
        var validation = await exposedServiceManager.ValidateTokenAsync(AiLocalMachine.ManagedHostId, null, cancellationToken);
        var zone = validation.Zones.FirstOrDefault(zone =>
            zone.Name.Equals(normalizedDomain, StringComparison.OrdinalIgnoreCase));
        if (zone is null)
        {
            throw new InvalidOperationException($"The saved Cloudflare token cannot manage {normalizedDomain}.");
        }

        var account = ResolveCloudflareAccount(validation.Accounts, zone);
        if (account is null)
        {
            throw new InvalidOperationException($"Cloudflare did not return an account that owns {normalizedDomain}.");
        }

        var gatewaySetup = await EnsureGatewayTunnelAsync(
            apiToken,
            account,
            zone,
            normalizedDomain,
            gatewaySubdomain,
            gatewaySettings.TunnelInstanceId,
            replaceExistingDnsRecord: false,
            installConnector: true,
            cancellationToken);
        steps.AddRange(gatewaySetup.Steps);
        warnings.AddRange(gatewaySetup.Warnings);

        if (!gatewaySetup.Success || gatewaySetup.RequiresDnsReplacement)
        {
            return new EdgeGatewayRemoteLmsRelaySetupResult(
                false,
                normalizedDomain,
                normalizedHostname,
                gatewaySetup.DnsTarget,
                gatewaySetup.Tunnel.Name,
                gatewaySetup.Summary,
                steps,
                warnings);
        }

        var existingRecords = await cloudflareDnsService.ListRecordsAsync(apiToken, zone.Id, cancellationToken);
        var existingRecord = existingRecords.FirstOrDefault(record =>
            record.Name.Trim().TrimEnd('.').Equals(normalizedHostname, StringComparison.OrdinalIgnoreCase));

        if (existingRecord is null)
        {
            await cloudflareDnsService.CreateRecordAsync(
                apiToken,
                zone.Id,
                new CloudflareDnsRecord(
                    string.Empty,
                    zone.Id,
                    normalizedHostname,
                    "CNAME",
                    gatewaySetup.DnsTarget,
                    true,
                    1,
                    cloudflareOptions.ManagedRecordComment,
                    null),
                cancellationToken);
            steps.Add($"Created proxied remote LMS DNS record {normalizedHostname} -> {gatewaySetup.DnsTarget}.");
        }
        else if (IsSameDnsTarget(existingRecord, gatewaySetup.DnsTarget))
        {
            steps.Add($"Remote LMS DNS record already points at {gatewaySetup.DnsTarget}.");
        }
        else
        {
            return new EdgeGatewayRemoteLmsRelaySetupResult(
                false,
                normalizedDomain,
                normalizedHostname,
                gatewaySetup.DnsTarget,
                gatewaySetup.Tunnel.Name,
                $"DNS already exists for {normalizedHostname} and points at {existingRecord.Content}. Choose a different host name or remove the conflicting DNS record.",
                steps,
                [$"Existing DNS record: {existingRecord.Type} {existingRecord.Name} -> {existingRecord.Content}."]);
        }

        var caddyServiceUrl = ResolveCaddyServiceUrl();
        var configuration = await cloudflareTunnelService.GetConfigurationAsync(
            apiToken,
            account.Id,
            gatewaySetup.Tunnel.Id,
            cancellationToken);
        await UpdateTunnelConfigurationIfChangedAsync(
            apiToken,
            account.Id,
            gatewaySetup.Tunnel.Id,
            configuration,
            new CloudflareTunnelConfiguration(MergeHostnameTunnelRoute(configuration.Routes, normalizedHostname, caddyServiceUrl)),
            cancellationToken);
        steps.Add($"Configured tunnel ingress {normalizedHostname} -> {caddyServiceUrl}.");

        return new EdgeGatewayRemoteLmsRelaySetupResult(
            true,
            normalizedDomain,
            normalizedHostname,
            gatewaySetup.DnsTarget,
            gatewaySetup.Tunnel.Name,
            $"{normalizedHostname} is ready for remote LMS SSH relay traffic.",
            steps,
            warnings);
    }

    public Task DeleteRouteAsync(Guid routeId, CancellationToken cancellationToken = default) =>
        store.DeleteRouteAsync(routeId, cancellationToken);

    public async Task DeletePublishedRouteAsync(Guid routeId, CancellationToken cancellationToken = default)
    {
        var route = await store.GetRouteAsync(routeId, cancellationToken);
        if (route is null)
        {
            return;
        }

        var normalizedDomain = EdgeGatewayRouteValidator.NormalizeDomainName(route.DomainName);
        var normalizedHostname = EdgeGatewayRouteValidator.NormalizeHostname(route.Hostname);
        var siblingRoutes = (await store.ListRoutesAsync(cancellationToken))
            .Where(candidate => candidate.Id != route.Id &&
                                candidate.Hostname.Equals(normalizedHostname, StringComparison.OrdinalIgnoreCase))
            .ToArray();
        if (siblingRoutes.Length > 0)
        {
            await DeleteLocalRouteAndApplyAsync(route, cancellationToken);
            return;
        }

        var settings = await GetGatewaySettingsAsync(cancellationToken);
        var gatewayDomainName = BuildGatewayDomainName(normalizedDomain, settings.GatewaySubdomain);
        var relativeHostname = ResolveRelativeHostname(normalizedHostname, normalizedDomain);
        var relayHostname = $"{relativeHostname}.{gatewayDomainName}";
        var wildcardHostname = $"*.{gatewayDomainName}";
        var apiToken = await ResolveSavedCloudflareTokenAsync(cancellationToken);
        var validation = await exposedServiceManager.ValidateTokenAsync(AiLocalMachine.ManagedHostId, null, cancellationToken);
        var zone = ResolveCleanupZone(validation.Zones, normalizedDomain);
        var account = ResolveCloudflareAccount(validation.Accounts, zone)
            ?? throw new InvalidOperationException($"Cloudflare did not return the account that owns {normalizedDomain}.");
        var records = await cloudflareDnsService.ListRecordsAsync(apiToken, zone.Id, cancellationToken);
        var routeRecord = records.FirstOrDefault(record =>
            NormalizeDnsHostname(record.Name).Equals(normalizedHostname, StringComparison.OrdinalIgnoreCase));
        if (routeRecord is not null &&
            (!IsManagedCloudflareDnsRecord(routeRecord) || !IsSameDnsTarget(routeRecord, relayHostname)))
        {
            throw new InvalidOperationException(
                $"LMS did not remove {normalizedHostname} because its DNS record is not the LMS-managed route for this application.");
        }

        var wildcardRecord = records.FirstOrDefault(record => IsWildcardRecordForDomain(record, gatewayDomainName));
        var tunnelId = TryExtractTunnelIdFromDnsTarget(wildcardRecord?.Content);
        var tunnels = await cloudflareTunnelService.ListTunnelsAsync(apiToken, account.Id, cancellationToken);
        var tunnel = string.IsNullOrWhiteSpace(tunnelId)
            ? tunnels.FirstOrDefault(item => !item.IsDeleted && item.Name.Equals(
                BuildEdgeTunnelBaseName(gatewayDomainName, settings.TunnelInstanceId), StringComparison.OrdinalIgnoreCase))
            : tunnels.FirstOrDefault(item => !item.IsDeleted && item.Id.Equals(tunnelId, StringComparison.OrdinalIgnoreCase));
        if (tunnel is null && routeRecord is null && wildcardRecord is null)
        {
            // The exact published footprint was already removed on a previous attempt.
            await DeleteLocalRouteAndApplyAsync(route, cancellationToken);
            return;
        }
        tunnelId = tunnel?.Id ?? tunnelId;
        var connectorStatus = await TryInspectLocalCloudflaredConnectorAsync(cancellationToken);
        if (!IsRelayTunnelOwnedByThisLms(tunnel, gatewayDomainName, settings.TunnelInstanceId, connectorStatus))
        {
            throw new InvalidOperationException($"LMS did not alter Cloudflare because tunnel {tunnelId} is not owned by this LMS instance.");
        }

        var configuration = await cloudflareTunnelService.GetConfigurationAsync(apiToken, account.Id, tunnelId, cancellationToken);
        var updatedRoutes = RemoveTunnelRoutes(
            configuration.Routes,
            new HashSet<string>([normalizedHostname], StringComparer.OrdinalIgnoreCase));
        await UpdateTunnelConfigurationIfChangedAsync(
            apiToken,
            account.Id,
            tunnelId,
            configuration,
            new CloudflareTunnelConfiguration(updatedRoutes),
            cancellationToken);

        if (routeRecord is not null)
        {
            await cloudflareDnsService.DeleteRecordAsync(apiToken, zone.Id, routeRecord.Id, cancellationToken);
        }

        await DeleteLocalRouteAndApplyAsync(route, cancellationToken);
    }

    private static CloudflareZone ResolveCleanupZone(IReadOnlyList<CloudflareZone> zones, string domain)
    {
        var matching = zones.Where(zone => zone.Name.Equals(domain, StringComparison.OrdinalIgnoreCase)).ToArray();
        var active = matching.Where(zone => zone.Status.Equals("active", StringComparison.OrdinalIgnoreCase)).ToArray();
        if (active.Length == 1) return active[0];
        if (active.Length == 0 && matching.Length == 1) return matching[0];
        throw new InvalidOperationException(matching.Length == 0
            ? $"The saved Cloudflare token cannot manage {domain}."
            : $"Cloudflare returned multiple candidate zones for {domain}. Cleanup stopped because the owning zone is ambiguous.");
    }

    private async Task DeleteLocalRouteAndApplyAsync(EdgeGatewayRoute route, CancellationToken cancellationToken)
    {
        await store.DeleteRouteAsync(route.Id, cancellationToken);
        try
        {
            var applied = await ApplyCaddyConfigurationAsync(cancellationToken);
            if (!applied.Success)
                throw new InvalidOperationException($"Cloudflare cleanup completed, but Caddy did not reload: {applied.Summary}");
        }
        catch
        {
            await store.SaveRouteAsync(route, CancellationToken.None);
            throw;
        }
    }

    public async Task<EdgeGatewayDiagnosticResult> TestRouteAsync(Guid routeId, CancellationToken cancellationToken = default)
    {
        var route = await store.GetRouteAsync(routeId, cancellationToken);
        if (route is null)
        {
            return new EdgeGatewayDiagnosticResult(EdgeGatewayDiagnosticStatus.Broken, "Route no longer exists.", []);
        }

        var checks = new List<string>();
        try
        {
            EdgeGatewayRouteValidator.ValidateRoute(route);
            checks.Add("Route fields are valid.");
        }
        catch (Exception exception)
        {
            var brokenRoute = route with
            {
                LastTestStatus = EdgeGatewayDiagnosticStatus.Broken,
                LastTestMessage = exception.Message,
                UpdatedAt = DateTimeOffset.UtcNow
            };
            await store.SaveRouteAsync(brokenRoute, cancellationToken);
            return new EdgeGatewayDiagnosticResult(EdgeGatewayDiagnosticStatus.Broken, exception.Message, [exception.Message]);
        }

        var targetUrl = EdgeGatewayRouteValidator.BuildTargetUrl(route);
        try
        {
            checks.Add(await ProbeBackendAsync(targetUrl, cancellationToken));
        }
        catch (Exception exception)
        {
            checks.Add($"Backend check failed: {exception.Message}");
            var updatedRoute = route with
            {
                LastTestStatus = EdgeGatewayDiagnosticStatus.Broken,
                LastTestMessage = "Backend target was not reachable from this LMS host.",
                UpdatedAt = DateTimeOffset.UtcNow
            };
            await store.SaveRouteAsync(updatedRoute, cancellationToken);
            return new EdgeGatewayDiagnosticResult(updatedRoute.LastTestStatus, updatedRoute.LastTestMessage, checks);
        }

        var generated = caddyfileGenerator.Generate([route], (await GetGatewaySettingsAsync(cancellationToken)).OriginKeyExchangePolicy);
        var validateResult = await caddyManager.ValidateAsync(generated, cancellationToken);
        checks.Add(validateResult.Success ? "Generated Caddy config validates." : validateResult.Summary);

        var status = validateResult.Success ? EdgeGatewayDiagnosticStatus.Good : EdgeGatewayDiagnosticStatus.Broken;
        var message = validateResult.Success
            ? "Route check passed."
            : validateResult.Summary;
        await store.SaveRouteAsync(route with
        {
            LastTestStatus = status,
            LastTestMessage = message,
            UpdatedAt = DateTimeOffset.UtcNow
        }, cancellationToken);

        return new EdgeGatewayDiagnosticResult(status, message, checks);
    }

    public async Task<EdgeGatewayCaddyApplyResult> VerifyPublishedHybridAsync(Guid routeId, CancellationToken cancellationToken = default)
    {
        var route = await store.GetRouteAsync(routeId, cancellationToken);
        if (route is not { Enabled: true }) throw new InvalidOperationException("Select an enabled published service.");
        EdgeGatewayRouteValidator.ValidateRoute(route);
        return await caddyManager.VerifyHybridOriginAsync(new UriBuilder(Uri.UriSchemeHttps, route.Hostname, 443).Uri, cancellationToken);
    }

    public Task<EdgeGatewayCaddyApplyResult> VerifyHybridOriginAsync(CancellationToken cancellationToken = default) =>
        caddyManager.VerifyHybridOriginAsync(new Uri(ResolveCaddyServiceUrl()), cancellationToken);

    public async Task<EdgeGatewayCaddyApplyResult> ApplyCaddyConfigurationAsync(CancellationToken cancellationToken = default)
    {
        await OriginPolicyGate.WaitAsync(cancellationToken);
        try
        {
            var routes = await store.ListRoutesAsync(cancellationToken);
            var settings = await GetGatewaySettingsAsync(cancellationToken);
            return await caddyManager.ApplyAsync(caddyfileGenerator.Generate(routes, settings.OriginKeyExchangePolicy), cancellationToken);
        }
        finally { OriginPolicyGate.Release(); }
    }

    public Task<EdgeGatewayCaddyApplyResult> RollbackCaddyConfigurationAsync(CancellationToken cancellationToken = default) =>
        caddyManager.RollbackAsync(cancellationToken);

    public async Task<EdgeGatewayCaddyApplyResult> PanicDisableAllRoutesAsync(CancellationToken cancellationToken = default)
    {
        await store.DisableAllRoutesAsync(DateTimeOffset.UtcNow, cancellationToken);
        return await ApplyCaddyConfigurationAsync(cancellationToken);
    }

    public Task<IReadOnlyList<EdgeGatewayAuditEntry>> ListAuditEntriesAsync(
        EdgeGatewayAuditFilter filter,
        CancellationToken cancellationToken = default) =>
        ListCollapsedAuditEntriesAsync(filter, cancellationToken);

    public async Task<EdgeGatewayAuthCheckResult> EvaluateAuthAsync(
        EdgeGatewayAuthCheckContext context,
        CancellationToken cancellationToken = default)
    {
        var requestedHost = NormalizeForwardedHost(context.ForwardedHost, context.Host);
        var requestedPath = string.IsNullOrWhiteSpace(context.ForwardedUri) ? "/" : context.ForwardedUri.Trim();
        var sourceIp = ResolveSourceIp(context.ForwardedFor, context.RemoteIpAddress);
        var userEmail = FindFirstValue(context.User, ClaimTypes.Email) ?? FindFirstValue(context.User, ClaimTypes.Name) ?? string.Empty;

        if (!IsTrustedAuthProxy(context.RemoteIpAddress))
        {
            return await AuditAndReturnAsync(
                null,
                requestedHost,
                requestedPath,
                sourceIp,
                userEmail,
                EdgeGatewayDecision.Denied,
                StatusForbidden,
                "Forward auth request did not come from a trusted local proxy.",
                EdgeGatewayAuthMode.Blocked,
                cancellationToken);
        }

        var route = await FindRouteForRequestAsync(requestedHost, requestedPath, enabledOnly: true, cancellationToken);
        if (route is null || !route.Enabled)
        {
            return await AuditAndReturnAsync(
                route,
                requestedHost,
                requestedPath,
                sourceIp,
                userEmail,
                EdgeGatewayDecision.Denied,
                StatusNotFound,
                "No enabled Edge Gateway route matched the requested hostname.",
                route?.AuthMode ?? EdgeGatewayAuthMode.Blocked,
                cancellationToken);
        }

        // A stale proxy configuration must not pick up a new route's policy, or vice versa.
        if (context.GuestRoute != EdgeGatewayCaddyfileGenerator.GuestRouteKey(route))
            return new EdgeGatewayAuthCheckResult(StatusForbidden, EdgeGatewayDecision.Denied, "Virtual machine route changed.");
        if (context.BrowserRoute != null && (route.AuthMode != EdgeGatewayAuthMode.ApplicationWorkspace ||
            context.BrowserRoute != EdgeGatewayCaddyfileGenerator.BrowserRouteKey(route)))
            return new EdgeGatewayAuthCheckResult(StatusForbidden, EdgeGatewayDecision.Denied, "Workspace route changed.");

        // Recovery is scoped to this LMS backend, not other applications behind the gateway.
        var isLocalLmsBackend = route.TargetScheme == EdgeGatewayTargetScheme.Http &&
            route.TargetPort == options.LmsForwardAuthPort && string.IsNullOrEmpty(route.TargetPathPrefix) &&
            (route.TargetHost.Equals("localhost", StringComparison.OrdinalIgnoreCase) ||
             (IPAddress.TryParse(route.TargetHost, out var targetAddress) && IPAddress.IsLoopback(targetAddress)));
        if (context.HasTemporaryRecoveryAccess && isLocalLmsBackend && route.AuthMode is not (EdgeGatewayAuthMode.PassThrough or EdgeGatewayAuthMode.Workspace or EdgeGatewayAuthMode.ApplicationWorkspace))
        {
            return await AllowAsync(route, requestedHost, requestedPath, sourceIp, userEmail, context.User,
                "Temporary setup code allowed LMS recovery access.", cancellationToken);
        }

        var configuredMode = route.AuthMode;
        route = route with { AuthMode = NormalizePublicAuthMode(route.AuthMode) };

        if (route.AuthMode == EdgeGatewayAuthMode.Blocked)
        {
            return await AuditAndReturnAsync(
                route,
                requestedHost,
                requestedPath,
                sourceIp,
                userEmail,
                EdgeGatewayDecision.Blocked,
                StatusForbidden,
                "Route is blocked.",
                route.AuthMode,
                cancellationToken);
        }

        if (route.AllowLanOnly && !IsLanAddress(sourceIp))
        {
            return await AuditAndReturnAsync(
                route,
                requestedHost,
                requestedPath,
                sourceIp,
                userEmail,
                EdgeGatewayDecision.Denied,
                StatusForbidden,
                "Route only allows LAN source addresses.",
                route.AuthMode,
                cancellationToken);
        }

        if (!await IsKnownIpAllowedAsync(route, sourceIp, cancellationToken))
        {
            return await AuditAndReturnAsync(
                route,
                requestedHost,
                requestedPath,
                sourceIp,
                userEmail,
                EdgeGatewayDecision.Denied,
                StatusForbidden,
                "Source IP did not match the route allow-list.",
                route.AuthMode,
                cancellationToken);
        }

        if (route.AuthMode == EdgeGatewayAuthMode.ApplicationWorkspace)
        {
            // Only the dedicated proxy check supplies a verified grant. Ordinary login,
            // consumer Workspace assignments, paired sessions and recovery cannot grant it.
            var allowed = !isLocalLmsBackend && context.BrowserRoute != null;
            return await AuditAndReturnAsync(route, requestedHost, "/", sourceIp, userEmail,
                allowed ? EdgeGatewayDecision.Allowed : EdgeGatewayDecision.Denied, allowed ? StatusOk : StatusForbidden,
                allowed ? "Application Workspace access granted." : "Launch from Application Workspace.", route.AuthMode, cancellationToken);
        }

        if (route.AuthMode == EdgeGatewayAuthMode.Workspace)
        {
            var allowed = context.WorkspaceResourceId == route.Id && !string.IsNullOrWhiteSpace(context.WorkspaceEmail)
                && !isLocalLmsBackend && IsUserAllowed(route, context.WorkspaceEmail) && string.IsNullOrWhiteSpace(route.AllowedGroups);
            var result = await AuditAndReturnAsync(route, requestedHost, requestedPath, sourceIp, context.WorkspaceEmail ?? "",
                allowed ? EdgeGatewayDecision.Allowed : EdgeGatewayDecision.Denied, allowed ? StatusOk : StatusForbidden,
                allowed ? "Workspace access granted." : "Workspace assignment and session required.", route.AuthMode, cancellationToken);
            return result with { WorkspaceResourceId = allowed ? route.Id : null };
        }

        if (route.AuthMode == EdgeGatewayAuthMode.PassThrough)
        {
            return await AllowAsync(route, requestedHost, requestedPath, sourceIp, userEmail, context.User, "Pass-through route.", cancellationToken);
        }

        if (route.AuthMode == EdgeGatewayAuthMode.TemporaryIpApproval)
        {
            var temporaryApprovalResult = await temporaryIpApprovalService.EvaluateAsync(
                route,
                new EdgeGatewayTemporaryIpApprovalCheckContext(
                    requestedHost,
                    requestedPath,
                    BuildRequestedUrl(requestedHost, requestedPath),
                    sourceIp,
                    context.CountryCode,
                    context.UserAgent),
                cancellationToken);

            if (temporaryApprovalResult.IsAllowed)
            {
                return await AllowTemporaryIpAsync(
                    route,
                    requestedHost,
                    requestedPath,
                    sourceIp,
                    temporaryApprovalResult.Reason,
                    cancellationToken);
            }

            return await AuditAndReturnAsync(
                route,
                requestedHost,
                requestedPath,
                sourceIp,
                string.Empty,
                EdgeGatewayDecision.Denied,
                route.TemporaryIpApprovalUseNotFoundResponse ? StatusNotFound : StatusForbidden,
                temporaryApprovalResult.Reason,
                route.AuthMode,
                cancellationToken);
        }

        // A short-lived SSH-issued challenge can read its exact public proof from the actual upstream.
        // It carries no user identity and does not authorise any other URL.
        if (isLocalLmsBackend && context.IsActiveDirectConnectProof &&
            requestedPath.StartsWith(EdgeGatewayAuthenticationPaths.DirectConnectProofPrefix, StringComparison.Ordinal))
            return new EdgeGatewayAuthCheckResult(StatusOk, EdgeGatewayDecision.Allowed, "LMS endpoint identity proof.");

        // Machine access is an additional, explicitly paired method only for the
        // exact LMS route. All network restrictions above continue to apply.
        if (isLocalLmsBackend && route.Id == context.PairedMachineRoute &&
            configuredMode == EdgeGatewayAuthMode.RequireMfa &&
            string.IsNullOrWhiteSpace(route.AllowedUsers) && string.IsNullOrWhiteSpace(route.AllowedGroups))
            return await AllowAsync(route, requestedHost, requestedPath, sourceIp, userEmail, context.User,
                "Verified paired LMS machine session.", cancellationToken);

        if (isLocalLmsBackend && context.LocalInterfaceAllowsDirectAccess)
        {
            return await AllowAsync(route, requestedHost, requestedPath, sourceIp, userEmail, context.User,
                "Saved LMS interface policy allows direct access.", cancellationToken);
        }

        if (context.User.Identity?.IsAuthenticated != true)
        {
            if (isLocalLmsBackend && context.HasPendingTemporarySetup)
            {
                const string reason = "Complete interface recovery using the installer code.";
                await AddAuditAsync(route, requestedHost, requestedPath, sourceIp, string.Empty,
                    EdgeGatewayDecision.Redirect, reason, route.AuthMode, cancellationToken);
                return new EdgeGatewayAuthCheckResult(StatusFound, EdgeGatewayDecision.Redirect, reason, "/setup");
            }
            return await RedirectToLoginAsync(route, requestedHost, requestedPath, sourceIp, "MFA/passkey required.", isLocalLmsBackend, cancellationToken);
        }

        if (!IsUserAllowed(route, userEmail))
        {
            return await AuditAndReturnAsync(
                route,
                requestedHost,
                requestedPath,
                sourceIp,
                userEmail,
                EdgeGatewayDecision.Denied,
                StatusForbidden,
                "Signed-in user is not in the route allow-list.",
                route.AuthMode,
                cancellationToken);
        }

        if (!IsGroupAllowed(route, context.User))
        {
            return await AuditAndReturnAsync(
                route,
                requestedHost,
                requestedPath,
                sourceIp,
                userEmail,
                EdgeGatewayDecision.Denied,
                StatusForbidden,
                "Signed-in user is not in an allowed group.",
                route.AuthMode,
                cancellationToken);
        }

        if (!IsMfaOrPasskeySatisfied(context.User))
        {
            return await RedirectToLoginAsync(route, requestedHost, requestedPath, sourceIp, "MFA/passkey required.", isLocalLmsBackend, cancellationToken);
        }

        // Recheck the lease after sign-in so a recycled address cannot silently receive future requests.
        if (route.VirtualMachineId is Guid guest &&
            (guestLease == null || !await guestLease.MatchesAsync(guest, route.TargetHost, cancellationToken)))
            return await AuditAndReturnAsync(route, requestedHost, requestedPath, sourceIp, userEmail,
                EdgeGatewayDecision.Denied, StatusForbidden, "The virtual machine address could not be verified.",
                route.AuthMode, cancellationToken);
        return await AllowAsync(route, requestedHost, requestedPath, sourceIp, userEmail, context.User, "Policy allowed.", cancellationToken);
    }

    public async Task<EdgeGatewayTemporaryIpApprovalCompletionViewModel> ApproveTemporaryIpAsync(
        string token,
        CancellationToken cancellationToken = default)
    {
        var result = await temporaryIpApprovalService.ApproveAsync(token, cancellationToken);
        return new EdgeGatewayTemporaryIpApprovalCompletionViewModel(
            result.Success,
            result.Title,
            result.Message,
            result.SourceIp,
            result.CountryCode,
            result.RouteName,
            result.PublicHostname,
            result.ApprovedUrl,
            result.IdleExpiresAtUtc,
            result.ExpiresAtUtc,
            result.IsBlocked);
    }

    public async Task<EdgeGatewayTemporaryIpApprovalCompletionViewModel> BlockTemporaryIpAsync(
        string token, bool confirmed, CancellationToken cancellationToken = default)
    {
        var result = await temporaryIpApprovalService.BlockAsync(token, confirmed, cancellationToken);
        return new(result.Success, result.Title, result.Message, result.SourceIp, result.CountryCode,
            result.RouteName, result.PublicHostname, result.ApprovedUrl, result.IdleExpiresAtUtc, result.ExpiresAtUtc, result.IsBlocked);
    }

    public async Task<string> BuildSafeReturnPathAsync(string targetUrl, CancellationToken cancellationToken = default)
    {
        if (!await IsSafeReturnTargetAsync(targetUrl, cancellationToken))
        {
            return "/";
        }

        return $"/edge-auth/return?target={Uri.EscapeDataString(targetUrl.Trim())}";
    }

    public async Task<bool> IsSafeReturnTargetAsync(string targetUrl, CancellationToken cancellationToken = default)
    {
        if (!Uri.TryCreate(targetUrl?.Trim(), UriKind.Absolute, out var uri) ||
            uri.Scheme is not ("http" or "https") ||
            string.IsNullOrWhiteSpace(uri.Host))
        {
            return false;
        }

        if (IsEdgeAuthenticationPath(uri.AbsolutePath))
        {
            return false;
        }

        var route = await FindRouteForRequestAsync(uri.Host, uri.AbsolutePath, enabledOnly: true, cancellationToken);
        return route is { Enabled: true };
    }

    private async Task<EdgeGatewayAuthCheckResult> AllowAsync(
        EdgeGatewayRoute route,
        string requestedHost,
        string requestedPath,
        string sourceIp,
        string userEmail,
        ClaimsPrincipal user,
        string reason,
        CancellationToken cancellationToken)
    {
        var groups = string.Join(",", ResolveGroups(user));
        await AddAuditAsync(route, requestedHost, requestedPath, sourceIp, userEmail, EdgeGatewayDecision.Allowed, reason, route.AuthMode, cancellationToken);
        return new EdgeGatewayAuthCheckResult(
            StatusOk,
            EdgeGatewayDecision.Allowed,
            reason,
            UserName: FindFirstValue(user, ClaimTypes.Name) ?? userEmail,
            UserEmail: userEmail,
            Groups: groups);
    }

    private async Task<EdgeGatewayAuthCheckResult> AllowTemporaryIpAsync(
        EdgeGatewayRoute route,
        string requestedHost,
        string requestedPath,
        string sourceIp,
        string reason,
        CancellationToken cancellationToken)
    {
        await AddAuditAsync(route, requestedHost, requestedPath, sourceIp, string.Empty, EdgeGatewayDecision.Allowed, reason, route.AuthMode, cancellationToken);
        return new EdgeGatewayAuthCheckResult(
            StatusOk,
            EdgeGatewayDecision.Allowed,
            reason,
            UserName: $"temporary-ip:{sourceIp}");
    }

    private async Task<EdgeGatewayAuthCheckResult> RedirectToLoginAsync(
        EdgeGatewayRoute route,
        string requestedHost,
        string requestedPath,
        string sourceIp,
        string reason,
        bool isLocalLmsBackend,
        CancellationToken cancellationToken)
    {
        var targetPath = IsEdgeAuthenticationPath(requestedPath) ? "/" : requestedPath;
        // The gateway authenticates the local LMS session. Returning to its ordinary login
        // page would prompt for the very same credential again.
        if (isLocalLmsBackend && targetPath.Split('?', 2)[0].Equals("/login", StringComparison.OrdinalIgnoreCase))
        {
            var query = System.Web.HttpUtility.ParseQueryString(targetPath.Split('?', 2).ElementAtOrDefault(1) ?? "");
            if (query.Count == 0 || query.Count == 1 && query.AllKeys[0] == "returnUrl")
            {
                var next = query["returnUrl"];
                targetPath = next is { Length: > 0 } && next.StartsWith('/') && !next.StartsWith("//") &&
                    !next.Contains('\\') && !next.Any(char.IsControl) &&
                    !next.Split('?', 2)[0].Equals("/login", StringComparison.OrdinalIgnoreCase) ? next : "/";
            }
        }
        var targetUrl = BuildRequestedUrl(requestedHost, targetPath);
        var safeReturnPath = await BuildSafeReturnPathAsync(targetUrl, cancellationToken);
        var loginPath =
            $"{EdgeGatewayAuthenticationPaths.Login}?returnUrl={Uri.EscapeDataString(safeReturnPath)}&error={Uri.EscapeDataString(reason)}";
        var location = string.IsNullOrWhiteSpace(options.PublicLoginBaseUrl)
            ? loginPath
            : $"{options.PublicLoginBaseUrl.TrimEnd('/')}{loginPath}";

        await AddAuditAsync(route, requestedHost, requestedPath, sourceIp, string.Empty, EdgeGatewayDecision.Redirect, reason, route.AuthMode, cancellationToken);
        return new EdgeGatewayAuthCheckResult(
            StatusFound,
            EdgeGatewayDecision.Redirect,
            reason,
            location);
    }

    private async Task<EdgeGatewayAuthCheckResult> AuditAndReturnAsync(
        EdgeGatewayRoute? route,
        string requestedHost,
        string requestedPath,
        string sourceIp,
        string userEmail,
        EdgeGatewayDecision decision,
        int statusCode,
        string reason,
        EdgeGatewayAuthMode authMode,
        CancellationToken cancellationToken)
    {
        await AddAuditAsync(route, requestedHost, requestedPath, sourceIp, userEmail, decision, reason, authMode, cancellationToken);
        return new EdgeGatewayAuthCheckResult(statusCode, decision, reason);
    }

    private async Task<IReadOnlyList<EdgeGatewayAuditEntry>> ListCollapsedAuditEntriesAsync(
        EdgeGatewayAuditFilter filter,
        CancellationToken cancellationToken)
    {
        var requestedTake = Math.Clamp(filter.Take, 1, 1000);
        var entries = await store.ListAuditEntriesAsync(
            filter.Hostname,
            filter.UserEmail,
            filter.Decision,
            filter.FromUtc,
            filter.ToUtc,
            Math.Min(requestedTake * 4, 1000),
            cancellationToken);

        return CollapseRepeatedAuditEntries(entries)
            .Take(requestedTake)
            .ToArray();
    }

    private async Task<EdgeGatewayRoute?> FindRouteForRequestAsync(
        string requestedHost,
        string requestedPath,
        bool enabledOnly,
        CancellationToken cancellationToken)
    {
        var normalizedHost = NormalizeForwardedHost(requestedHost, requestedHost);
        var pathOnly = ExtractPathOnly(requestedPath);
        var routes = await store.ListRoutesAsync(cancellationToken);

        return routes
            .Where(route =>
                route.Hostname.Equals(normalizedHost, StringComparison.OrdinalIgnoreCase) &&
                (!enabledOnly || route.Enabled) &&
                RoutePathMatches(route.TargetPathPrefix, pathOnly))
            .OrderByDescending(route => EdgeGatewayRouteValidator.NormalizePathPrefix(route.TargetPathPrefix).Length)
            .FirstOrDefault();
    }

    private static bool RoutePathMatches(string? routePathPrefix, string requestedPath)
    {
        var prefix = EdgeGatewayRouteValidator.NormalizePathPrefix(routePathPrefix);
        if (string.IsNullOrWhiteSpace(prefix))
        {
            return true;
        }

        var normalizedPath = ExtractPathOnly(requestedPath);
        return normalizedPath.Equals(prefix, StringComparison.OrdinalIgnoreCase) ||
               normalizedPath.StartsWith($"{prefix}/", StringComparison.OrdinalIgnoreCase);
    }

    private static string ExtractPathOnly(string? requestedPath)
    {
        var normalized = string.IsNullOrWhiteSpace(requestedPath) ? "/" : requestedPath.Trim();
        if (!normalized.StartsWith("/", StringComparison.Ordinal))
        {
            normalized = $"/{normalized}";
        }

        var queryIndex = normalized.IndexOf('?', StringComparison.Ordinal);
        return queryIndex < 0 ? normalized : normalized[..queryIndex];
    }

    private Task AddAuditAsync(
        EdgeGatewayRoute? route,
        string hostname,
        string requestedPath,
        string sourceIp,
        string userEmail,
        EdgeGatewayDecision decision,
        string reason,
        EdgeGatewayAuthMode authMode,
        CancellationToken cancellationToken) =>
        AddAuditEntryUnlessRepeatedAsync(
            route,
            hostname,
            requestedPath,
            sourceIp,
            userEmail,
            decision,
            reason,
            authMode,
            cancellationToken);

    private async Task AddAuditEntryUnlessRepeatedAsync(
        EdgeGatewayRoute? route,
        string hostname,
        string requestedPath,
        string sourceIp,
        string userEmail,
        EdgeGatewayDecision decision,
        string reason,
        EdgeGatewayAuthMode authMode,
        CancellationToken cancellationToken)
    {
        var timestampUtc = DateTimeOffset.UtcNow;
        var recentEntries = await store.ListAuditEntriesAsync(
            hostname,
            string.IsNullOrWhiteSpace(userEmail) ? null : userEmail,
            decision.ToString(),
            timestampUtc.Subtract(AuditDeduplicationWindow),
            timestampUtc,
            take: 25,
            cancellationToken);

        if (recentEntries.Any(entry => IsSameAuditBucket(
                entry,
                route,
                hostname,
                sourceIp,
                userEmail,
                decision,
                reason,
                authMode)))
        {
            return;
        }

        await store.AddAuditEntryAsync(
            new EdgeGatewayAuditEntry(
                Guid.NewGuid(),
                timestampUtc,
                hostname,
                route?.Id,
                requestedPath,
                sourceIp,
                userEmail,
                decision,
                reason,
                authMode),
            cancellationToken);
    }

    private static IReadOnlyList<EdgeGatewayAuditEntry> CollapseRepeatedAuditEntries(
        IReadOnlyList<EdgeGatewayAuditEntry> entries)
    {
        var collapsed = new List<EdgeGatewayAuditEntry>(entries.Count);
        foreach (var entry in entries.OrderByDescending(static item => item.TimestampUtc))
        {
            if (collapsed.Any(existing =>
                    entry.TimestampUtc <= existing.TimestampUtc &&
                    existing.TimestampUtc - entry.TimestampUtc <= AuditDeduplicationWindow &&
                    IsSameAuditBucket(
                        entry,
                        existing.RouteId,
                        existing.Hostname,
                        existing.SourceIp,
                        existing.UserEmail,
                        existing.Decision,
                        existing.Reason,
                        existing.AuthMode)))
            {
                continue;
            }

            collapsed.Add(entry);
        }

        return collapsed;
    }

    private static bool IsSameAuditBucket(
        EdgeGatewayAuditEntry entry,
        EdgeGatewayRoute? route,
        string hostname,
        string sourceIp,
        string userEmail,
        EdgeGatewayDecision decision,
        string reason,
        EdgeGatewayAuthMode authMode) =>
        IsSameAuditBucket(
            entry,
            route?.Id,
            hostname,
            sourceIp,
            userEmail,
            decision,
            reason,
            authMode);

    private static bool IsSameAuditBucket(
        EdgeGatewayAuditEntry entry,
        Guid? routeId,
        string hostname,
        string sourceIp,
        string userEmail,
        EdgeGatewayDecision decision,
        string reason,
        EdgeGatewayAuthMode authMode) =>
        entry.RouteId == routeId &&
        entry.Decision == decision &&
        entry.AuthMode == authMode &&
        string.Equals(entry.Hostname, hostname, StringComparison.OrdinalIgnoreCase) &&
        string.Equals(entry.SourceIp, sourceIp, StringComparison.OrdinalIgnoreCase) &&
        string.Equals(entry.UserEmail, userEmail, StringComparison.OrdinalIgnoreCase) &&
        string.Equals(entry.Reason, reason, StringComparison.Ordinal);

    private bool IsTrustedAuthProxy(IPAddress? remoteIpAddress)
    {
        if (remoteIpAddress is null)
        {
            return false;
        }

        if (IPAddress.IsLoopback(remoteIpAddress))
        {
            return true;
        }

        var entries = options.TrustedProxyCidrs
            .Where(TrustedNetworkMatcher.IsValidAddressOrCidr)
            .Select(item => new TrustedNetworkEntry(Guid.NewGuid(), item, item, string.Empty, true, true, false, false, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow))
            .ToArray();
        return TrustedNetworkMatcher.Match(remoteIpAddress, entries) is not null;
    }

    private async Task<bool> IsKnownIpAllowedAsync(EdgeGatewayRoute route, string sourceIp, CancellationToken ct)
    {
        var allowed = EdgeGatewayRouteValidator.SplitList(route.AllowKnownIps);
        if (allowed.Count == 0)
        {
            return true;
        }

        if (!IPAddress.TryParse(sourceIp, out var parsed))
        {
            return false;
        }

        var allowMatch = false;
        foreach (var reference in allowed.Where(NetworkAliasName.Reference))
        {
            var deny = reference.StartsWith('!');
            var matches = addressLists == null ? null : await addressLists.ContainsAsync(reference[(deny ? 2 : 1)..], parsed, ct);
            if (matches == null || deny && matches.Value) return false;
            if (!deny && matches.Value) allowMatch = true;
        }
        if (allowMatch || allowed.All(a=>a.StartsWith("!@",StringComparison.Ordinal))) return true;
        var entries = allowed
            .Where(TrustedNetworkMatcher.IsValidAddressOrCidr)
            .Select(item => new TrustedNetworkEntry(Guid.NewGuid(), item, item, string.Empty, true, true, false, false, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow))
            .ToArray();
        return TrustedNetworkMatcher.Match(parsed, entries) is not null;
    }

    private static bool IsLanAddress(string sourceIp)
    {
        if (!IPAddress.TryParse(sourceIp, out var address))
        {
            return false;
        }

        if (IPAddress.IsLoopback(address))
        {
            return true;
        }

        if (address.AddressFamily == AddressFamily.InterNetwork ||
            address.IsIPv4MappedToIPv6)
        {
            var bytes = (address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address).GetAddressBytes();
            return bytes[0] == 10 ||
                   bytes[0] == 172 && bytes[1] is >= 16 and <= 31 ||
                   bytes[0] == 192 && bytes[1] == 168 ||
                   bytes[0] == 169 && bytes[1] == 254;
        }

        return address.IsIPv6LinkLocal || address.IsIPv6SiteLocal;
    }

    private static bool IsUserAllowed(EdgeGatewayRoute route, string userEmail)
    {
        var allowedUsers = EdgeGatewayRouteValidator.SplitList(route.AllowedUsers);
        return allowedUsers.Count == 0 ||
               allowedUsers.Contains(userEmail, StringComparer.OrdinalIgnoreCase);
    }

    private static bool IsGroupAllowed(EdgeGatewayRoute route, ClaimsPrincipal user)
    {
        var allowedGroups = EdgeGatewayRouteValidator.SplitList(route.AllowedGroups);
        if (allowedGroups.Count == 0)
        {
            return true;
        }

        var groups = ResolveGroups(user);
        return allowedGroups.Intersect(groups, StringComparer.OrdinalIgnoreCase).Any();
    }

    private static IReadOnlyList<string> ResolveGroups(ClaimsPrincipal user) =>
        user.Claims
            .Where(static claim => claim.Type is ClaimTypes.GroupSid or ClaimTypes.Role or "groups" or "lms:group")
            .Select(static claim => claim.Value)
            .Where(static value => !string.IsNullOrWhiteSpace(value))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

    private static bool IsMfaSatisfied(ClaimsPrincipal user) =>
        user.HasClaim("lms:mfa", "true") ||
        user.HasClaim("amr", "mfa") ||
        user.HasClaim("amr", "otp");

    public static bool IsPasskeySatisfied(ClaimsPrincipal user) =>
        user.HasClaim("lms:passkey", "true") ||
        user.HasClaim("amr", "passkey") ||
        user.HasClaim("amr", "webauthn");

    public static bool IsMfaOrPasskeySatisfied(ClaimsPrincipal user) =>
        IsMfaSatisfied(user) || IsPasskeySatisfied(user);

    private static EdgeGatewayAuthMode NormalizePublicAuthMode(EdgeGatewayAuthMode authMode) => authMode switch
    {
        EdgeGatewayAuthMode.PassThrough => EdgeGatewayAuthMode.PassThrough,
        EdgeGatewayAuthMode.Blocked => EdgeGatewayAuthMode.Blocked,
        EdgeGatewayAuthMode.Workspace => EdgeGatewayAuthMode.Workspace,
        EdgeGatewayAuthMode.ApplicationWorkspace => EdgeGatewayAuthMode.ApplicationWorkspace,
        EdgeGatewayAuthMode.TemporaryIpApproval => EdgeGatewayAuthMode.TemporaryIpApproval,
        _ => EdgeGatewayAuthMode.RequireMfa
    };

    private static string NormalizeForwardedHost(string forwardedHost, string fallbackHost)
    {
        var value = string.IsNullOrWhiteSpace(forwardedHost) ? fallbackHost : forwardedHost;
        var host = value.Split(',')[0].Trim();
        if (host.StartsWith("[", StringComparison.Ordinal))
        {
            var closingIndex = host.IndexOf(']');
            return closingIndex > 0 ? host[1..closingIndex].ToLowerInvariant() : host.ToLowerInvariant();
        }

        var colonIndex = host.IndexOf(':');
        return (colonIndex > 0 ? host[..colonIndex] : host).Trim().TrimEnd('.').ToLowerInvariant();
    }

    private static string ResolveSourceIp(string forwardedFor, IPAddress? remoteIpAddress)
    {
        var firstForwarded = (forwardedFor ?? string.Empty)
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .FirstOrDefault();
        return string.IsNullOrWhiteSpace(firstForwarded)
            ? remoteIpAddress?.ToString() ?? string.Empty
            : firstForwarded;
    }

    private static string BuildRequestedUrl(string hostname, string requestedPath)
    {
        var path = string.IsNullOrWhiteSpace(requestedPath) ? "/" : requestedPath;
        return $"https://{hostname}{(path.StartsWith('/') ? path : $"/{path}")}";
    }

    private static bool IsEdgeAuthenticationPath(string requestedPath)
    {
        if (string.IsNullOrWhiteSpace(requestedPath))
        {
            return false;
        }

        var path = requestedPath.Split('?', 2)[0].Trim();
        return IsPathOrChild(path, EdgeGatewayAuthenticationPaths.Login) ||
               IsPathOrChild(path, EdgeGatewayAuthenticationPaths.ApiPrefix) ||
               IsPathOrChild(path, "/edge-auth");
    }

    private static bool IsPathOrChild(string path, string prefix) =>
        path.Equals(prefix, StringComparison.OrdinalIgnoreCase) ||
        path.StartsWith($"{prefix}/", StringComparison.OrdinalIgnoreCase);

    private async Task<EdgeRuntimePrepareAttempt> EnsureCaddyReadyForPublishingAsync(
        List<string> steps,
        List<string> warnings,
        CancellationToken cancellationToken)
    {
        try
        {
            var caddy = await caddyIntegrationService.GetDashboardAsync(cancellationToken);
            if (!caddy.IsInstalled)
            {
                steps.Add("Caddy is not installed on this LMS host; installing it before publishing.");
                var install = await caddyIntegrationService.InstallAsync(cancellationToken);
                steps.Add(install.Summary);
                if (!install.Success)
                {
                    return new EdgeRuntimePrepareAttempt(false, $"Caddy install failed: {install.Summary}");
                }

                caddy = await caddyIntegrationService.GetDashboardAsync(cancellationToken);
            }

            if (!caddy.IsServiceActive)
            {
                steps.Add("Caddy is installed but not running; restarting it before publishing.");
                var restart = await caddyIntegrationService.RestartAsync(cancellationToken);
                steps.Add(restart.Summary);
                if (!restart.Success)
                {
                    return new EdgeRuntimePrepareAttempt(false, $"Caddy could not be started: {restart.Summary}");
                }

                caddy = await caddyIntegrationService.GetDashboardAsync(cancellationToken);
            }

            if (!caddy.IsConfigurationValid)
            {
                return new EdgeRuntimePrepareAttempt(
                    false,
                    $"Caddy is installed but its current configuration does not validate: {caddy.ValidationSummary}");
            }

            steps.Add("Caddy is installed, running, and ready for Edge Gateway routing.");
            return new EdgeRuntimePrepareAttempt(true, "Caddy is ready.");
        }
        catch (Exception exception)
        {
            return new EdgeRuntimePrepareAttempt(false, $"Caddy could not be prepared for publishing: {exception.Message}");
        }
    }

    private async Task<string> ResolveSavedCloudflareTokenAsync(CancellationToken cancellationToken)
    {
        var settings = await cloudflareExposureStore.GetSettingsAsync(AiLocalMachine.ManagedHostId, cancellationToken);
        if (string.IsNullOrWhiteSpace(settings?.ApiTokenSecretReference))
        {
            throw new InvalidOperationException("No saved Cloudflare API token is registered for the local LMS host.");
        }

        var token = await secretStore.ResolveSecretAsync(settings.ApiTokenSecretReference, cancellationToken);
        if (string.IsNullOrWhiteSpace(token))
        {
            throw new InvalidOperationException("The saved Cloudflare API token could not be resolved. Save the token again before provisioning Edge Gateway.");
        }

        return token.Trim();
    }

    private string ResolveCaddyServiceUrl() =>
        string.IsNullOrWhiteSpace(options.CaddyLocalServiceUrl)
            ? "http://localhost:8443"
            : options.CaddyLocalServiceUrl.Trim();

    private static async Task<string> ProbeBackendAsync(string targetUrl, CancellationToken cancellationToken)
    {
        using var handler = new HttpClientHandler
        {
            ServerCertificateCustomValidationCallback = HttpClientHandler.DangerousAcceptAnyServerCertificateValidator
        };
        using var httpClient = new HttpClient(handler)
        {
            Timeout = TimeSpan.FromSeconds(5)
        };

        using var headRequest = new HttpRequestMessage(HttpMethod.Head, targetUrl);
        using var headResponse = await httpClient.SendAsync(
            headRequest,
            HttpCompletionOption.ResponseHeadersRead,
            cancellationToken);

        if (headResponse.StatusCode is not HttpStatusCode.MethodNotAllowed and not HttpStatusCode.NotImplemented)
        {
            return $"Backend responded to HEAD with HTTP {(int)headResponse.StatusCode}.";
        }

        using var getRequest = new HttpRequestMessage(HttpMethod.Get, targetUrl);
        using var getResponse = await httpClient.SendAsync(
            getRequest,
            HttpCompletionOption.ResponseHeadersRead,
            cancellationToken);
        return $"Backend does not support HEAD; GET responded with HTTP {(int)getResponse.StatusCode}.";
    }

    private async Task<GatewayTunnelSetupAttempt> EnsureGatewayTunnelAsync(
        string apiToken,
        CloudflareAccount account,
        CloudflareZone zone,
        string normalizedDomain,
        string gatewaySubdomain,
        string tunnelInstanceId,
        bool replaceExistingDnsRecord,
        bool installConnector,
        CancellationToken cancellationToken)
    {
        var steps = new List<string>();
        var warnings = new List<string>();
        var gatewayDomainName = BuildGatewayDomainName(normalizedDomain, gatewaySubdomain);
        var wildcardHostname = $"*.{gatewayDomainName}";
        var caddyServiceUrl = ResolveCaddyServiceUrl();
        var existingRecords = await cloudflareDnsService.ListRecordsAsync(apiToken, zone.Id, cancellationToken);
        var existingWildcardRecord = existingRecords.FirstOrDefault(record => IsWildcardRecordForDomain(record, gatewayDomainName));
        var tunnels = await cloudflareTunnelService.ListTunnelsAsync(apiToken, account.Id, cancellationToken);
        var connectorStatus = await TryInspectLocalCloudflaredConnectorAsync(cancellationToken);
        var tunnelBaseName = BuildEdgeTunnelBaseName(gatewayDomainName, tunnelInstanceId);
        var tunnelName = BuildUniqueEdgeTunnelName(tunnelBaseName, tunnels);
        var connectorTunnel = ResolveConnectorTunnel(tunnels, connectorStatus);
        var tunnel = ResolveDesiredEdgeGatewayTunnel(tunnels, connectorTunnel, tunnelBaseName);
        if (tunnel is not null)
        {
            steps.Add(IsLocalConnectorTunnel(tunnel, connectorStatus)
                ? connectorStatus?.IsRunning == true
                    ? $"Local cloudflared already uses the LMS Edge Gateway tunnel {tunnel.Name}."
                    : $"Local cloudflared already uses the LMS Edge Gateway tunnel {tunnel.Name}, but the service is not active."
                : $"Reused Cloudflare Tunnel {tunnel.Name} for this LMS relay namespace.");
        }

        if (tunnel is null)
        {
            tunnel = await cloudflareTunnelService.CreateTunnelAsync(apiToken, account.Id, tunnelName, cancellationToken);
            steps.Add($"Created Cloudflare Tunnel {tunnel.Name}.");
        }

        var replaceExistingConnector = ShouldReplaceLocalCloudflaredConnector(connectorStatus, tunnel.Id);
        if (installConnector && replaceExistingConnector)
        {
            steps.Add(BuildCloudflaredReplacementStep(connectorStatus, tunnel.Name));
        }

        var dnsTarget = $"{tunnel.Id}.cfargotunnel.com";
        if (existingWildcardRecord is null)
        {
            await cloudflareDnsService.CreateRecordAsync(
                apiToken,
                zone.Id,
                new CloudflareDnsRecord(
                    string.Empty,
                    zone.Id,
                    wildcardHostname,
                    "CNAME",
                    dnsTarget,
                    true,
                    1,
                    cloudflareOptions.ManagedRecordComment,
                    null),
                cancellationToken);
            steps.Add($"Created scoped wildcard DNS record {wildcardHostname} -> {dnsTarget}.");
        }
        else if (IsSameDnsTarget(existingWildcardRecord, dnsTarget))
        {
            steps.Add($"Scoped wildcard DNS already points at {dnsTarget}.");
        }
        else if (!replaceExistingDnsRecord)
        {
            return new GatewayTunnelSetupAttempt(
                false,
                true,
                tunnel,
                dnsTarget,
                gatewayDomainName,
                wildcardHostname,
                caddyServiceUrl,
                $"Scoped wildcard DNS already exists for {gatewayDomainName} and points at {existingWildcardRecord.Content}. Confirm replacement to point it at the LMS Edge Gateway tunnel.",
                steps,
                [$"Existing scoped wildcard DNS record: {existingWildcardRecord.Type} {existingWildcardRecord.Name} -> {existingWildcardRecord.Content}."]);
        }
        else
        {
            await cloudflareDnsService.DeleteRecordAsync(apiToken, zone.Id, existingWildcardRecord.Id, cancellationToken);
            await cloudflareDnsService.CreateRecordAsync(
                apiToken,
                zone.Id,
                new CloudflareDnsRecord(
                    string.Empty,
                    zone.Id,
                    wildcardHostname,
                    "CNAME",
                    dnsTarget,
                    true,
                    1,
                    cloudflareOptions.ManagedRecordComment,
                    null),
                cancellationToken);
            steps.Add($"Replaced scoped wildcard DNS record with {wildcardHostname} -> {dnsTarget}.");
        }

        var configuration = await cloudflareTunnelService.GetConfigurationAsync(apiToken, account.Id, tunnel.Id, cancellationToken);
        await UpdateTunnelConfigurationIfChangedAsync(
            apiToken,
            account.Id,
            tunnel.Id,
            configuration,
            new CloudflareTunnelConfiguration(MergeWildcardTunnelRoute(configuration.Routes, wildcardHostname, caddyServiceUrl)),
            cancellationToken);
        steps.Add($"Configured tunnel ingress {wildcardHostname} -> {caddyServiceUrl}.");

        var connectorSucceeded = true;
        if (installConnector)
        {
            var connectorResult = await EnsureLocalCloudflaredConnectorAsync(
                apiToken,
                account.Id,
                tunnel.Id,
                tunnel.Name,
                connectorStatus,
                replaceExistingConnector,
                cancellationToken);
            connectorSucceeded = connectorResult.Succeeded;
            if (!connectorResult.Succeeded)
            {
                warnings.Add(connectorResult.Summary);
            }

            steps.Add(connectorResult.Summary);
        }

        return new GatewayTunnelSetupAttempt(
            connectorSucceeded,
            false,
            tunnel,
            dnsTarget,
            gatewayDomainName,
            wildcardHostname,
            caddyServiceUrl,
            connectorSucceeded
                ? $"Cloudflare tunnel and scoped wildcard are configured for {gatewayDomainName}."
                : $"Cloudflare tunnel and scoped wildcard are configured for {gatewayDomainName}, but the local cloudflared connector is not running.",
            steps,
            warnings);
    }

    private async Task<EdgeGatewaySettings> SelectAvailableRelayNamespaceAsync(
        string apiToken, CloudflareValidationResult validation, CloudflareZone selectedZone,
        EdgeGatewaySettings settings, List<string> steps, CancellationToken cancellationToken)
    {
        var records = await cloudflareDnsService.ListRecordsAsync(apiToken, selectedZone.Id, cancellationToken);
        var gateway = BuildGatewayDomainName(selectedZone.Name, settings.GatewaySubdomain);
        if (!records.Any(record => IsDnsRecordInRelayNamespace(record, gateway))) return settings;
        var account = ResolveCloudflareAccount(validation.Accounts, selectedZone)!;
        var tunnels = await cloudflareTunnelService.ListTunnelsAsync(apiToken, account.Id, cancellationToken);
        var connector = await TryInspectLocalCloudflaredConnectorAsync(cancellationToken);
        var wildcard = records.FirstOrDefault(record => IsWildcardRecordForDomain(record, gateway));
        var tunnelId = TryExtractTunnelIdFromDnsTarget(wildcard?.Content);
        if (wildcard?.Type.Equals("CNAME", StringComparison.OrdinalIgnoreCase) == true &&
            IsRelayTunnelOwnedByThisLms(tunnels.FirstOrDefault(tunnel => tunnel.Id.Equals(tunnelId, StringComparison.OrdinalIgnoreCase)),
                gateway, settings.TunnelInstanceId, connector)) return settings;

        if ((await store.ListRoutesAsync(cancellationToken)).Count > 0)
            throw new InvalidOperationException($"{gateway} is already used by another relay or DNS record. Clean up the conflicting relay first; LMS kept this host's existing route addresses unchanged.");

        // This setting is shared by all zones: check them before changing it.
        var zoneRecords = new List<(CloudflareZone Zone, IReadOnlyList<CloudflareDnsRecord> Records)> { (selectedZone, records) };
        foreach (var zone in validation.Zones.Where(zone => zone.Id != selectedZone.Id))
        {
            if (settings.GatewaySubdomain.Contains('.')) break;
            var others = await cloudflareDnsService.ListRecordsAsync(apiToken, zone.Id, cancellationToken);
            var otherGateway = BuildGatewayDomainName(zone.Name, settings.GatewaySubdomain);
            var otherAccount = ResolveCloudflareAccount(validation.Accounts, zone)
                ?? throw new InvalidOperationException("Cannot verify existing relays before selecting a new namespace.");
            var otherTunnels = await cloudflareTunnelService.ListTunnelsAsync(apiToken, otherAccount.Id, cancellationToken);
            if (others.Any(record => IsWildcardRecordForDomain(record, otherGateway) &&
                IsRelayTunnelOwnedByThisLms(otherTunnels.FirstOrDefault(tunnel => tunnel.Id.Equals(TryExtractTunnelIdFromDnsTarget(record.Content), StringComparison.OrdinalIgnoreCase)),
                    otherGateway, settings.TunnelInstanceId, connector)))
                throw new InvalidOperationException($"{gateway} is occupied. Clean up that conflict first; an existing relay in {zone.Name} still uses this host's namespace.");
            zoneRecords.Add((zone, others));
        }
        var parts = settings.GatewaySubdomain.Split('.', 2);
        for (var suffix = 1; suffix < 1000; suffix++)
        {
            var number = suffix.ToString(System.Globalization.CultureInfo.InvariantCulture);
            var label = parts[0][..Math.Min(parts[0].Length, 63 - number.Length)].TrimEnd('-') + number;
            var candidate = settings.GatewaySubdomain.Equals(selectedZone.Name, StringComparison.OrdinalIgnoreCase)
                ? "relay" + number : label + (parts.Length > 1 ? "." + parts[1] : "");
            if (zoneRecords.Any(item => item.Records.Any(record => IsDnsRecordInRelayNamespace(record, BuildGatewayDomainName(item.Zone.Name, candidate))))) continue;
            var updated = settings with { GatewaySubdomain = candidate, UpdatedAtUtc = DateTimeOffset.UtcNow };
            await settingsStore.SaveAsync(updated, cancellationToken);
            steps.Add($"{gateway} is already in use and was preserved. Selected {BuildGatewayDomainName(selectedZone.Name, candidate)} instead.");
            return updated;
        }
        throw new InvalidOperationException("No unused relay namespace was found after checking 999 numbered alternatives. Choose another relay name.");
    }

    private async Task<string> GetGatewaySubdomainAsync(CancellationToken cancellationToken) =>
        (await GetGatewaySettingsAsync(cancellationToken)).GatewaySubdomain;

    private async Task<EdgeGatewaySettings> GetGatewaySettingsAsync(CancellationToken cancellationToken)
    {
        var settings = await settingsStore.GetAsync(cancellationToken);
        var gatewaySubdomain = NormalizeGatewaySubdomain(settings.GatewaySubdomain);
        var tunnelInstanceId = NormalizeTunnelInstanceId(settings.TunnelInstanceId);
        if (settings.GatewaySubdomain == gatewaySubdomain &&
            settings.TunnelInstanceId == tunnelInstanceId)
        {
            return settings;
        }

        var updated = settings with
        {
            GatewaySubdomain = gatewaySubdomain,
            TunnelInstanceId = tunnelInstanceId,
            UpdatedAtUtc = DateTimeOffset.UtcNow
        };
        await settingsStore.SaveAsync(updated, cancellationToken);
        return updated;
    }

    private static string BuildGatewayDomainName(string zoneDomainName, string gatewaySubdomain)
    {
        var normalizedZoneDomain = EdgeGatewayRouteValidator.NormalizeDomainName(zoneDomainName);
        var normalizedNamespace = NormalizeGatewaySubdomain(gatewaySubdomain);
        if (normalizedNamespace.Equals(normalizedZoneDomain, StringComparison.OrdinalIgnoreCase) ||
            normalizedNamespace.EndsWith($".{normalizedZoneDomain}", StringComparison.OrdinalIgnoreCase))
        {
            return EdgeGatewayRouteValidator.NormalizeDomainName(normalizedNamespace);
        }

        if (normalizedNamespace.Contains('.', StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                $"Edge Gateway relay namespace {normalizedNamespace} is outside Cloudflare zone {normalizedZoneDomain}. Enter a single label such as relay or a hostname under {normalizedZoneDomain}.");
        }

        return EdgeGatewayRouteValidator.NormalizeDomainName($"{normalizedNamespace}.{normalizedZoneDomain}");
    }

    private static string NormalizeGatewaySubdomain(string? gatewaySubdomain)
    {
        var value = string.IsNullOrWhiteSpace(gatewaySubdomain)
            ? EdgeGatewayDefaultNamespace.BuildForMachineName(Environment.MachineName)
            : gatewaySubdomain.Trim().TrimEnd('.').ToLowerInvariant();
        if (value.StartsWith("*.", StringComparison.Ordinal))
        {
            value = value[2..];
        }

        value = value.Trim('.');
        if (value.Contains('*') ||
            value.Contains('/') ||
            value.Contains('\\') ||
            value.Contains(' '))
        {
            throw new InvalidOperationException("Edge Gateway relay namespace must be a DNS label such as lms-host-relay, or a hostname under the selected Cloudflare zone.");
        }

        _ = value.Contains('.', StringComparison.Ordinal)
            ? EdgeGatewayRouteValidator.NormalizeDomainName(value)
            : EdgeGatewayRouteValidator.NormalizeHostname($"{value}.example.test");
        return value;
    }

    private static string BuildUniqueEdgeTunnelName(string baseName, IReadOnlyList<CloudflareTunnel> existingTunnels)
    {
        var usedNames = existingTunnels
            .Where(static tunnel => !tunnel.IsDeleted)
            .Select(static tunnel => tunnel.Name)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        if (!usedNames.Contains(baseName))
        {
            return baseName;
        }

        for (var suffix = 2; suffix < 1000; suffix++)
        {
            var candidate = $"{baseName}-{suffix}";
            if (!usedNames.Contains(candidate))
            {
                return candidate;
            }
        }

        return $"{baseName}-{DateTimeOffset.UtcNow.ToUnixTimeSeconds()}";
    }

    private string BuildEdgeTunnelBaseName(string domainName, string tunnelInstanceId)
    {
        var slug = string.Concat(
                domainName
                    .Trim()
                    .ToLowerInvariant()
                    .Select(static character => char.IsLetterOrDigit(character) ? character : '-'))
            .Trim('-');

        if (string.IsNullOrWhiteSpace(slug))
        {
            slug = "domain";
        }

        var prefix = string.IsNullOrWhiteSpace(cloudflareOptions.ManagedTunnelNamePrefix)
            ? "linux-made-sane"
            : cloudflareOptions.ManagedTunnelNamePrefix.Trim();
        var instanceSlug = BuildTunnelInstanceSlug(tunnelInstanceId);
        return $"{prefix}-edge-{slug[..Math.Min(slug.Length, 32)]}-{instanceSlug}";
    }

    private bool IsRelayTunnelOwnedByThisLms(
        CloudflareTunnel? tunnel,
        string gatewayDomainName,
        string tunnelInstanceId,
        CloudflaredConnectorStatus? connectorStatus) =>
        tunnel is not null &&
        !tunnel.IsDeleted &&
        (tunnel.Name.Equals(BuildEdgeTunnelBaseName(gatewayDomainName, tunnelInstanceId), StringComparison.OrdinalIgnoreCase) ||
         IsLocalConnectorTunnel(tunnel, connectorStatus));

    private static bool IsLocalConnectorTunnel(
        CloudflareTunnel tunnel,
        CloudflaredConnectorStatus? connectorStatus) =>
        connectorStatus is { IsInstalled: true } &&
        !string.IsNullOrWhiteSpace(connectorStatus.TunnelId) &&
        tunnel.Id.Equals(connectorStatus.TunnelId, StringComparison.OrdinalIgnoreCase);

    private static CloudflareTunnel? ResolveDesiredEdgeGatewayTunnel(
        IReadOnlyList<CloudflareTunnel> tunnels,
        CloudflareTunnel? connectorTunnel,
        string tunnelBaseName)
    {
        if (connectorTunnel is not null)
        {
            return connectorTunnel;
        }

        return tunnels.FirstOrDefault(tunnel =>
            !tunnel.IsDeleted &&
            tunnel.Name.Equals(tunnelBaseName, StringComparison.OrdinalIgnoreCase));
    }

    private static bool ShouldReplaceLocalCloudflaredConnector(
        CloudflaredConnectorStatus? connectorStatus,
        string desiredTunnelId) =>
        connectorStatus is { IsInstalled: true } &&
        (string.IsNullOrWhiteSpace(connectorStatus.TunnelId) ||
         !connectorStatus.TunnelId.Equals(desiredTunnelId, StringComparison.OrdinalIgnoreCase));

    private static string BuildCloudflaredReplacementStep(
        CloudflaredConnectorStatus? connectorStatus,
        string tunnelName)
    {
        if (connectorStatus is not { IsInstalled: true })
        {
            return $"LMS will install cloudflared for Edge Gateway tunnel {tunnelName}.";
        }

        return string.IsNullOrWhiteSpace(connectorStatus.TunnelId)
            ? $"Local cloudflared is already installed without a readable tunnel id; LMS will replace it with Edge Gateway tunnel {tunnelName}."
            : $"Local cloudflared is attached to tunnel {connectorStatus.TunnelId}; LMS will replace it with Edge Gateway tunnel {tunnelName}.";
    }

    private static string NormalizeTunnelInstanceId(string? tunnelInstanceId)
    {
        var normalized = string.Concat((tunnelInstanceId ?? string.Empty)
            .Where(static character => char.IsLetterOrDigit(character)))
            .ToLowerInvariant();
        return normalized.Length >= 8 ? normalized : Guid.NewGuid().ToString("N");
    }

    private static string BuildTunnelInstanceSlug(string tunnelInstanceId)
    {
        var normalized = NormalizeTunnelInstanceId(tunnelInstanceId);
        return normalized[..Math.Min(normalized.Length, 12)];
    }

    private static CloudflareAccount? ResolveCloudflareAccount(
        IReadOnlyList<CloudflareAccount> accounts,
        CloudflareZone zone)
    {
        if (!string.IsNullOrWhiteSpace(zone.AccountId))
        {
            var byId = accounts.FirstOrDefault(account =>
                account.Id.Equals(zone.AccountId, StringComparison.Ordinal));
            if (byId is not null)
            {
                return byId;
            }

            return new CloudflareAccount(
                zone.AccountId,
                string.IsNullOrWhiteSpace(zone.AccountName) ? zone.Name : zone.AccountName,
                string.Empty,
                null);
        }

        if (!string.IsNullOrWhiteSpace(zone.AccountName))
        {
            var byName = accounts.FirstOrDefault(account =>
                account.Name.Equals(zone.AccountName, StringComparison.OrdinalIgnoreCase));
            if (byName is not null)
            {
                return byName;
            }
        }

        return accounts.Count == 1 ? accounts[0] : null;
    }

    private static bool IsWildcardRecordForDomain(CloudflareDnsRecord record, string domainName)
    {
        var name = (record.Name ?? string.Empty).Trim().TrimEnd('.');
        var wildcard = $"*.{domainName}";
        return name.Equals(wildcard, StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsSameDnsTarget(CloudflareDnsRecord record, string dnsTarget) =>
        record.Type.Equals("CNAME", StringComparison.OrdinalIgnoreCase) &&
        record.Content.Trim().TrimEnd('.').Equals(dnsTarget.Trim().TrimEnd('.'), StringComparison.OrdinalIgnoreCase);

    private bool IsResettableEdgeGatewayDnsRecord(
        CloudflareDnsRecord record,
        ISet<string> routeHostnames,
        ISet<string> routeRelayHostnames,
        ISet<string> ownedTunnelDnsTargets)
    {
        if (!IsManagedCloudflareDnsRecord(record))
        {
            return false;
        }

        var name = NormalizeDnsHostname(record.Name);
        var content = NormalizeDnsHostname(record.Content);
        return routeHostnames.Contains(name) &&
               (ownedTunnelDnsTargets.Contains(content) || routeRelayHostnames.Contains(content));
    }

    private static bool IsDnsRecordInRelayNamespace(CloudflareDnsRecord record, string gatewayDomainName) =>
        IsWildcardRecordForDomain(record, gatewayDomainName) ||
        IsHostnameInsideDomain(record.Name, gatewayDomainName);

    private static bool IsDnsRecordPointingIntoRelayNamespace(CloudflareDnsRecord record, string gatewayDomainName) =>
        record.Type.Equals("CNAME", StringComparison.OrdinalIgnoreCase) &&
        IsHostnameInsideDomain(record.Content, gatewayDomainName);

    private static bool IsHostnameInsideDomain(string? hostname, string domainName)
    {
        var normalizedHostname = NormalizeDnsHostname(hostname);
        if (string.IsNullOrWhiteSpace(normalizedHostname))
        {
            return false;
        }

        var normalizedDomain = NormalizeDnsHostname(domainName);
        return normalizedHostname.Equals(normalizedDomain, StringComparison.OrdinalIgnoreCase) ||
               normalizedHostname.EndsWith($".{normalizedDomain}", StringComparison.OrdinalIgnoreCase);
    }

    private static string NormalizeDnsHostname(string? hostname) =>
        (hostname ?? string.Empty).Trim().TrimEnd('.');

    private bool IsManagedCloudflareDnsRecord(CloudflareDnsRecord record) =>
        !string.IsNullOrWhiteSpace(record.Comment) &&
        record.Comment.Contains(cloudflareOptions.ManagedRecordComment, StringComparison.OrdinalIgnoreCase);

    private static string? TryExtractTunnelIdFromDnsTarget(string? dnsTarget)
    {
        if (string.IsNullOrWhiteSpace(dnsTarget) ||
            !dnsTarget.EndsWith(".cfargotunnel.com", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        return dnsTarget[..^".cfargotunnel.com".Length].Trim().TrimEnd('.');
    }

    private static IReadOnlyList<CloudflareTunnelRoute> MergeWildcardTunnelRoute(
        IReadOnlyList<CloudflareTunnelRoute> existingRoutes,
        string wildcardHostname,
        string caddyServiceUrl) =>
        MergeHostnameTunnelRoute(existingRoutes, wildcardHostname, caddyServiceUrl);

    private Task UpdateTunnelConfigurationIfChangedAsync(
        string apiToken,
        string accountId,
        string tunnelId,
        CloudflareTunnelConfiguration current,
        CloudflareTunnelConfiguration desired,
        CancellationToken cancellationToken) =>
        current.Routes.SequenceEqual(desired.Routes)
            ? Task.CompletedTask
            : cloudflareTunnelService.UpdateConfigurationAsync(apiToken, accountId, tunnelId, desired, cancellationToken);

    private static IReadOnlyList<CloudflareTunnelRoute> RemoveWildcardTunnelRoute(
        IReadOnlyList<CloudflareTunnelRoute> existingRoutes,
        string wildcardHostname)
    {
        var routes = existingRoutes
            .Where(route => string.IsNullOrWhiteSpace(route.Hostname) ||
                            !route.Hostname.Equals(wildcardHostname, StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (routes.All(static route => !string.IsNullOrWhiteSpace(route.Hostname)))
        {
            routes.Add(new CloudflareTunnelRoute(string.Empty, "http_status:404"));
        }

        return routes;
    }

    private static IReadOnlyList<CloudflareTunnelRoute> RemoveTunnelRoutes(
        IReadOnlyList<CloudflareTunnelRoute> existingRoutes,
        ISet<string> hostnames)
    {
        var routes = existingRoutes
            .Where(route => string.IsNullOrWhiteSpace(route.Hostname) ||
                            !hostnames.Contains(route.Hostname.Trim().TrimEnd('.')))
            .ToList();
        if (routes.All(static route => !string.IsNullOrWhiteSpace(route.Hostname)))
        {
            routes.Add(new CloudflareTunnelRoute(string.Empty, "http_status:404"));
        }

        return routes;
    }

    private static IReadOnlyList<CloudflareTunnelRoute> MergeHostnameTunnelRoute(
        IReadOnlyList<CloudflareTunnelRoute> existingRoutes,
        string hostname,
        string caddyServiceUrl)
    {
        // Ingress uses the first matching rule. Preserve other services' order and
        // the catch-all, including when saving a change to authentication only.
        var routes = existingRoutes.ToList();
        var index = routes.FindIndex(route => route.Hostname.Equals(hostname, StringComparison.OrdinalIgnoreCase));
        var desired = new CloudflareTunnelRoute(hostname, caddyServiceUrl, BuildEdgeGatewayOriginRequest(caddyServiceUrl));
        if (index >= 0)
        {
            routes[index] = desired with { Hostname = routes[index].Hostname };
        }
        else
        {
            var fallbackIndex = routes.FindIndex(route => string.IsNullOrWhiteSpace(route.Hostname));
            routes.Insert(fallbackIndex >= 0 ? fallbackIndex : routes.Count, desired);
        }

        if (routes.All(static route => !string.IsNullOrWhiteSpace(route.Hostname)))
        {
            routes.Add(new CloudflareTunnelRoute(string.Empty, "http_status:404"));
        }

        return routes;
    }

    private static string ResolveRelativeHostname(string hostname, string domainName)
    {
        if (hostname.Equals(domainName, StringComparison.OrdinalIgnoreCase))
        {
            return "root";
        }

        var suffix = $".{domainName}";
        if (!hostname.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("The route hostname must sit inside the selected Cloudflare zone.");
        }

        return hostname[..^suffix.Length];
    }

    private static CloudflareOriginRequestSettings BuildEdgeGatewayOriginRequest(string caddyServiceUrl)
    {
        if (!Uri.TryCreate(caddyServiceUrl, UriKind.Absolute, out var uri))
        {
            return CloudflareOriginRequestSettings.Default;
        }

        var isLocalHttps = uri.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) &&
                           (uri.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase) ||
                            uri.Host.Equals("127.0.0.1", StringComparison.OrdinalIgnoreCase) ||
                            uri.Host.Equals("::1", StringComparison.OrdinalIgnoreCase));
        return CloudflareOriginRequestSettings.Default with
        {
            NoTlsVerify = isLocalHttps
        };
    }

    private async Task<CloudflaredInstallAttempt> EnsureLocalCloudflaredConnectorAsync(
        string apiToken,
        string accountId,
        string tunnelId,
        string tunnelName,
        CloudflaredConnectorStatus? connectorStatus,
        bool replaceExistingConnector,
        CancellationToken cancellationToken)
    {
        if (connectorStatus is { IsInstalled: true })
        {
            if (!string.IsNullOrWhiteSpace(connectorStatus.TunnelId) &&
                connectorStatus.TunnelId.Equals(tunnelId, StringComparison.OrdinalIgnoreCase))
            {
                if (connectorStatus.IsRunning)
                {
                    return new CloudflaredInstallAttempt(true, $"cloudflared is already running for tunnel {tunnelName}.");
                }

                return await TryStartLocalCloudflaredServiceAsync(tunnelName, cancellationToken);
            }

            if (replaceExistingConnector)
            {
                var replacement = await ReplaceLocalCloudflaredConnectorAsync(
                    apiToken,
                    accountId,
                    tunnelId,
                    connectorStatus.TunnelId,
                    cancellationToken);
                return replacement.Succeeded
                    ? replacement with { Summary = $"Replaced existing cloudflared connector with LMS Edge Gateway tunnel {tunnelName}." }
                    : replacement;
            }

            return new CloudflaredInstallAttempt(
                false,
                string.IsNullOrWhiteSpace(connectorStatus.TunnelId)
                    ? "cloudflared is already installed on this LMS host, so Edge Gateway did not attempt a second service install."
                    : $"cloudflared is already installed for tunnel {connectorStatus.TunnelId}. Edge Gateway must reuse that tunnel or the public hostname will return Cloudflare 1033.");
        }

        return await TryInstallLocalCloudflaredConnectorAsync(apiToken, accountId, tunnelId, cancellationToken);
    }

    private async Task<CloudflaredInstallAttempt> ReplaceLocalCloudflaredConnectorAsync(
        string apiToken,
        string accountId,
        string tunnelId,
        string? previousTunnelId,
        CancellationToken cancellationToken)
    {
        var script = string.Join(
            '\n',
            [
                "sudo systemctl stop cloudflared.service >/dev/null 2>&1 || true",
                "if command -v cloudflared >/dev/null 2>&1; then",
                "  sudo cloudflared service uninstall >/dev/null 2>&1 || true",
                "fi",
                "sudo systemctl daemon-reload >/dev/null 2>&1 || true"
            ]);

        try
        {
            var result = await commandExecutionService.ExecuteAsync(
                AiLocalMachine.CreateManagedHost(),
                WrapShellCommand(script),
                cancellationToken: cancellationToken);
            if (!result.IsSuccess)
            {
                return new CloudflaredInstallAttempt(
                    false,
                    $"cloudflared is installed for tunnel {previousTunnelId ?? "unknown"}, but LMS could not remove the legacy service: {FirstNonEmpty(result.StandardError, result.StandardOutput, $"exit {result.ExitCode}")}");
            }
        }
        catch (Exception exception)
        {
            return new CloudflaredInstallAttempt(
                false,
                $"cloudflared is installed for tunnel {previousTunnelId ?? "unknown"}, but LMS could not remove the legacy service: {exception.Message}");
        }

        return await TryInstallLocalCloudflaredConnectorAsync(apiToken, accountId, tunnelId, cancellationToken);
    }

    private async Task<CloudflaredInstallAttempt> TryStartLocalCloudflaredServiceAsync(
        string tunnelName,
        CancellationToken cancellationToken)
    {
        var script = string.Join(
            '\n',
            [
                "sudo systemctl enable --now cloudflared.service >/dev/null 2>&1 || sudo systemctl start cloudflared.service",
                "systemctl is-active cloudflared.service"
            ]);

        try
        {
            var result = await commandExecutionService.ExecuteAsync(
                AiLocalMachine.CreateManagedHost(),
                WrapShellCommand(script),
                cancellationToken: cancellationToken);
            return result.IsSuccess
                ? new CloudflaredInstallAttempt(true, $"cloudflared service started for tunnel {tunnelName}.")
                : new CloudflaredInstallAttempt(false, $"cloudflared is installed for tunnel {tunnelName}, but LMS could not start it: {FirstNonEmpty(result.StandardError, result.StandardOutput, $"exit {result.ExitCode}")}");
        }
        catch (Exception exception)
        {
            return new CloudflaredInstallAttempt(false, $"cloudflared is installed for tunnel {tunnelName}, but LMS could not start it: {exception.Message}");
        }
    }

    private async Task<CloudflaredInstallAttempt> TryInstallLocalCloudflaredConnectorAsync(
        string apiToken,
        string accountId,
        string tunnelId,
        CancellationToken cancellationToken)
    {
        string tunnelToken;
        try
        {
            tunnelToken = await cloudflareTunnelService.GetTunnelTokenAsync(apiToken, accountId, tunnelId, cancellationToken);
        }
        catch (Exception exception)
        {
            return new CloudflaredInstallAttempt(false, $"Cloudflare tunnel was created, but LMS could not fetch the tunnel connector token: {exception.Message}");
        }

        if (string.IsNullOrWhiteSpace(tunnelToken))
        {
            return new CloudflaredInstallAttempt(false, "Cloudflare tunnel was created, but Cloudflare did not return a connector token.");
        }

        var script = string.Join(
            '\n',
            [
                BuildEnsureCloudflaredInstalledScript(),
                $"sudo cloudflared service install {QuoteShellArgument(tunnelToken.Trim())}",
                "sudo systemctl enable --now cloudflared.service >/dev/null 2>&1 || sudo systemctl start cloudflared.service",
                "systemctl is-active cloudflared.service"
            ]);

        try
        {
            var result = await commandExecutionService.ExecuteAsync(
                AiLocalMachine.CreateManagedHost(),
                WrapShellCommand(script),
                cancellationToken: cancellationToken);
            return result.IsSuccess
                ? new CloudflaredInstallAttempt(true, "cloudflared connector is installed and running for this tunnel.")
                : new CloudflaredInstallAttempt(false, $"cloudflared connector install did not complete: {FirstNonEmpty(result.StandardError, result.StandardOutput, $"exit {result.ExitCode}")}");
        }
        catch (Exception exception)
        {
            return new CloudflaredInstallAttempt(false, $"cloudflared connector install could not be run on this LMS host: {exception.Message}");
        }
    }

    private static string BuildEnsureCloudflaredInstalledScript() =>
        string.Join(
            '\n',
            [
                "download_file() {",
                "  url=\"$1\"",
                "  destination=\"$2\"",
                "  if command -v curl >/dev/null 2>&1; then",
                "    curl -fsSL \"$url\" -o \"$destination\"",
                "  elif command -v wget >/dev/null 2>&1; then",
                "    wget -qO \"$destination\" \"$url\"",
                "  else",
                "    echo 'curl or wget is required to download cloudflared.' >&2",
                "    return 127",
                "  fi",
                "}",
                "install_cloudflared() {",
                "  if command -v cloudflared >/dev/null 2>&1; then",
                "    return 0",
                "  fi",
                "  echo 'cloudflared is not installed; installing it now.'",
                "  arch=$(uname -m)",
                "  case \"$arch\" in",
                "    x86_64|amd64) deb_arch='amd64'; rpm_arch='x86_64' ;;",
                "    aarch64|arm64) deb_arch='arm64'; rpm_arch='aarch64' ;;",
                "    armv7l|armhf) deb_arch='armhf'; rpm_arch='' ;;",
                "    *) echo \"Unsupported cloudflared architecture: $arch\" >&2; return 127 ;;",
                "  esac",
                "  tmp_dir=$(mktemp -d)",
                "  trap 'rm -rf \"$tmp_dir\"' EXIT",
                "  if command -v dpkg >/dev/null 2>&1; then",
                "    package=\"$tmp_dir/cloudflared.deb\"",
                "    download_file \"https://github.com/cloudflare/cloudflared/releases/latest/download/cloudflared-linux-${deb_arch}.deb\" \"$package\"",
                "    sudo dpkg -i \"$package\"",
                "  elif command -v rpm >/dev/null 2>&1 && [ -n \"$rpm_arch\" ]; then",
                "    package=\"$tmp_dir/cloudflared.rpm\"",
                "    download_file \"https://github.com/cloudflare/cloudflared/releases/latest/download/cloudflared-linux-${rpm_arch}.rpm\" \"$package\"",
                "    sudo rpm -Uvh \"$package\"",
                "  else",
                "    echo 'This Linux distribution cannot be auto-configured for cloudflared by LMS yet.' >&2",
                "    return 127",
                "  fi",
                "  command -v cloudflared >/dev/null 2>&1",
                "}",
                "install_cloudflared"
            ]);

    private async Task<CloudflaredConnectorStatus?> TryInspectLocalCloudflaredConnectorAsync(CancellationToken cancellationToken)
    {
        try
        {
            var result = await commandExecutionService.ExecuteAsync(
                AiLocalMachine.CreateManagedHost(),
                BuildCloudflaredInspectionCommand(),
                cancellationToken: cancellationToken);

            if (!result.IsSuccess && string.IsNullOrWhiteSpace(result.StandardOutput))
            {
                return null;
            }

            return ParseCloudflaredConnectorStatus(result.StandardOutput);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            return null;
        }
    }

    private static string BuildCloudflaredInspectionCommand()
    {
        var script = """
            fragment=$(systemctl show -p FragmentPath --value cloudflared.service 2>/dev/null || true)
            active=$(systemctl is-active cloudflared.service 2>/dev/null || true)
            binary=$(command -v cloudflared 2>/dev/null || true)
            if [ -n "$binary" ]; then binary_installed=1; else binary_installed=0; fi
            if [ -n "$fragment" ] && [ -f "$fragment" ]; then
              printf 'binary=%s\ninstalled=1\nactive=%s\nfragment=%s\n' "$binary_installed" "$active" "$fragment"
              python3 - "$fragment" <<'LMS_CONNECTOR_IDENTITY'
            """ + "\n" + BuildCloudflaredTunnelIdentityScript() + "\nLMS_CONNECTOR_IDENTITY\n" + """
            else
              printf 'binary=%s\ninstalled=0\nactive=%s\nfragment=%s\n' "$binary_installed" "$active" "$fragment"
            fi
            """;
        return WrapShellCommand(script);
    }

    // Keep connector credentials inside this process. Command output/history receives
    // only the decoded tunnel UUID, including when the token file needs elevation.
    internal static string BuildCloudflaredTunnelIdentityScript() => """
        import base64, json, pathlib, shlex, subprocess, sys, uuid
        def read_private(path):
            try:
                return pathlib.Path(path).read_text().strip()
            except PermissionError:
                result = subprocess.run(['sudo', '-n', 'cat', '--', path], capture_output=True, text=True, timeout=5)
                if result.returncode != 0:
                    raise PermissionError('Cannot read connector identity')
                return result.stdout.strip()
        try:
            unit = read_private(sys.argv[1]).replace('\\\n', '')
            lines = [line.split('=', 1)[1] for line in unit.splitlines() if line.startswith('ExecStart=')]
            args = shlex.split(lines[-1]) if lines else []
            def option(name):
                for i, arg in enumerate(args):
                    if arg == name and i + 1 < len(args): return args[i + 1]
                    if arg.startswith(name + '='): return arg.split('=', 1)[1]
                return None
            token_path = option('--token-file')
            token = read_private(token_path) if token_path else option('--token')
            payload = json.loads(base64.urlsafe_b64decode(token + '=' * (-len(token) % 4)))
            tunnel_id = str(uuid.UUID(payload['t']))
            print('tunnel_id=' + tunnel_id)
        except Exception:
            print('identity_status=unreadable')
        """;

    private static CloudflaredConnectorStatus ParseCloudflaredConnectorStatus(string output)
    {
        var values = output
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(static line => line.Split('=', 2))
            .Where(static parts => parts.Length == 2)
            .ToDictionary(static parts => parts[0], static parts => parts[1], StringComparer.OrdinalIgnoreCase);

        var isInstalled = values.TryGetValue("installed", out var installedValue) &&
                          installedValue == "1";
        var isBinaryInstalled = isInstalled ||
                                (values.TryGetValue("binary", out var binaryValue) && binaryValue == "1");
        var isRunning = values.TryGetValue("active", out var activeValue) &&
                        activeValue.Equals("active", StringComparison.OrdinalIgnoreCase);
        values.TryGetValue("fragment", out var serviceFilePath);
        values.TryGetValue("exec", out var execLine);

        return new CloudflaredConnectorStatus(
            isBinaryInstalled,
            isInstalled,
            isRunning,
            string.IsNullOrWhiteSpace(serviceFilePath) ? null : serviceFilePath,
            values.TryGetValue("tunnel_id", out var tunnelId) && !string.IsNullOrWhiteSpace(tunnelId)
                ? tunnelId.Trim() : TryExtractTunnelIdFromExecStart(execLine));
    }

    private static string? TryExtractTunnelIdFromExecStart(string? execLine)
    {
        if (string.IsNullOrWhiteSpace(execLine))
        {
            return null;
        }

        const string marker = "--token ";
        var tokenIndex = execLine.IndexOf(marker, StringComparison.Ordinal);
        if (tokenIndex < 0)
        {
            return null;
        }

        var rawToken = execLine[(tokenIndex + marker.Length)..].Trim();
        var firstSpaceIndex = rawToken.IndexOf(' ');
        var token = firstSpaceIndex >= 0 ? rawToken[..firstSpaceIndex] : rawToken;
        return TryExtractTunnelIdFromServiceToken(token.Trim('\'', '"'));
    }

    private static string? TryExtractTunnelIdFromServiceToken(string token)
    {
        try
        {
            var normalizedToken = token.Trim()
                .Replace('-', '+')
                .Replace('_', '/');
            var padding = normalizedToken.Length % 4;
            if (padding > 0)
            {
                normalizedToken = normalizedToken.PadRight(normalizedToken.Length + (4 - padding), '=');
            }

            var json = Encoding.UTF8.GetString(Convert.FromBase64String(normalizedToken));
            using var document = JsonDocument.Parse(json);
            return document.RootElement.TryGetProperty("t", out var tunnelIdElement)
                ? tunnelIdElement.GetString()
                : null;
        }
        catch
        {
            return null;
        }
    }

    private static CloudflareTunnel? ResolveConnectorTunnel(
        IReadOnlyList<CloudflareTunnel> tunnels,
        CloudflaredConnectorStatus? connectorStatus)
    {
        if (connectorStatus is not { IsInstalled: true } ||
            string.IsNullOrWhiteSpace(connectorStatus.TunnelId))
        {
            return null;
        }

        return tunnels.FirstOrDefault(tunnel =>
            !tunnel.IsDeleted &&
            tunnel.Id.Equals(connectorStatus.TunnelId, StringComparison.OrdinalIgnoreCase));
    }

    private static string WrapShellCommand(string script) =>
        $"/bin/sh -lc {QuoteShellArgument(script)}";

    private static string QuoteShellArgument(string value) =>
        value.Length == 0
            ? "''"
            : $"'{value.Replace("'", "'\"'\"'")}'";

    private static string FirstNonEmpty(params string?[] values) =>
        values.FirstOrDefault(static value => !string.IsNullOrWhiteSpace(value))?.Trim() ?? string.Empty;

    private sealed record EdgeRuntimePrepareAttempt(bool Succeeded, string Summary);

    private sealed record CloudflaredInstallAttempt(bool Succeeded, string Summary);

    private sealed record CloudflaredConnectorStatus(
        bool IsBinaryInstalled,
        bool IsInstalled,
        bool IsRunning,
        string? ServiceFilePath,
        string? TunnelId);

    private sealed record GatewayTunnelSetupAttempt(
        bool Success,
        bool RequiresDnsReplacement,
        CloudflareTunnel Tunnel,
        string DnsTarget,
        string GatewayDomainName,
        string WildcardHostname,
        string CaddyServiceUrl,
        string Summary,
        IReadOnlyList<string> Steps,
        IReadOnlyList<string> Warnings);

    private static EdgeGatewayRouteListItem MapListItem(EdgeGatewayRoute route) =>
        new(
            route.Id,
            route.Enabled,
            route.DisplayName,
            route.Hostname,
            route.DomainName,
            route.TargetPathPrefix,
            route.StripPathPrefix,
            route.ForwardPathPrefix,
            EdgeGatewayRouteValidator.BuildTargetUrl(route),
            NormalizePublicAuthMode(route.AuthMode),
            route.UsePublicHostHeader,
            route.StripForwardedFor,
            route.SkipUpstreamTlsVerification,
            route.TemporaryIpApprovalRecipients,
            route.TemporaryIpApprovalAllowedCountryCodes,
            route.TemporaryIpApprovalUseNotFoundResponse,
            route.TemporaryIpApprovalIdleTimeoutMinutes,
            route.TemporaryIpApprovalMaxLifetimeMinutes,
            route.LastTestStatus,
            route.LastTestMessage,
            route.UpdatedAt);

    private static string NormalizeRequiredText(string? value, string errorMessage)
    {
        var normalized = (value ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(normalized))
        {
            throw new InvalidOperationException(errorMessage);
        }

        return normalized;
    }

    private static string NormalizeHostnameOrSubdomain(string value, string domainName)
    {
        var trimmed = (value ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(trimmed))
        {
            throw new InvalidOperationException("Enter a route hostname or subdomain.");
        }

        if (trimmed.Contains('.', StringComparison.Ordinal))
        {
            return EdgeGatewayRouteValidator.NormalizeHostname(trimmed);
        }

        return EdgeGatewayRouteValidator.NormalizeHostname($"{trimmed}.{domainName}");
    }

    private static string NormalizeCsvOrLines(string? value) =>
        string.Join(", ", EdgeGatewayRouteValidator.SplitList(value));

    private static string NormalizeCountryCodeTextBlock(string? value) =>
        string.Join(
            ", ",
            (value ?? string.Empty)
                .Split([',', '\n', '\r', ';', ' '], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(static item => item.Trim().ToUpperInvariant())
                .Where(static item => item.Length == 2 && item.All(char.IsLetter))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(static item => item, StringComparer.OrdinalIgnoreCase));

    private static int? NormalizeOptionalMinutes(int? value, int minimum, int maximum) =>
        value.HasValue ? Math.Clamp(value.Value, minimum, maximum) : null;

    private static string? FindFirstValue(ClaimsPrincipal user, string claimType) =>
        user.FindFirst(claimType)?.Value;
}
