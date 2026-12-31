// Copyright (c) 2026 LMS Developer. All rights reserved.
// Applicable licence and release scope: see LICENSE.md for details.

using System.Text;
using System.Text.Json;
using System.Net;
using System.Net.Sockets;
using System.Net.NetworkInformation;
using LinuxMadeSane.Core.Abstractions;
using LinuxMadeSane.Core.Enums;
using LinuxMadeSane.Core.Models.Caddy;
using LinuxMadeSane.Core.Models.RdpOptimizer;
using LinuxMadeSane.Infrastructure.Persistence;
using LinuxMadeSane.Infrastructure.Persistence.Entities;
using Microsoft.EntityFrameworkCore;

namespace LinuxMadeSane.Infrastructure.Services;

public sealed class SqliteCaddyIntegrationDataService(
    LinuxMadeSaneDbContext dbContext,
    IPackageManagementService packageManagementService,
    IServiceManagementService serviceManagementService,
    ILinuxCommandRunner commandRunner) : ICaddyIntegrationDataService
{
    private const string PackageName = "caddy";
    private const string ServiceName = "caddy";
    private const string MainConfigPath = "/etc/caddy/Caddyfile";
    private const string ManagedRootDirectory = "/etc/caddy/linuxmadesane";
    private const string ManagedConfigPath = "/etc/caddy/linuxmadesane/reverse-proxies.caddy";
    private const string ManagedImportLine = "import /etc/caddy/linuxmadesane/reverse-proxies.caddy";

    public async Task<CaddyIntegrationSnapshot> GetSnapshotAsync(CancellationToken cancellationToken = default)
    {
        var routesTask = dbContext.CaddyProxyRoutes
            .AsNoTracking()
            .OrderBy(route => route.Name)
            .ToArrayAsync(cancellationToken);
        var packagesTask = packageManagementService.InspectAsync([PackageName], cancellationToken);
        var servicesTask = serviceManagementService.InspectAsync([ServiceName], cancellationToken);

        await Task.WhenAll(routesTask, packagesTask, servicesTask);

        var package = packagesTask.Result.FirstOrDefault();
        var service = servicesTask.Result.FirstOrDefault();
        var routes = routesTask.Result.Select(Map).ToArray();
        var isInstalled = package?.IsInstalled == true;
        var mainConfigText = await ReadTextOrDefaultAsync(MainConfigPath, cancellationToken);
        var importConfigured = mainConfigText.Contains(ManagedImportLine, StringComparison.Ordinal);
        var version = isInstalled ? await GetInstalledVersionAsync(cancellationToken) : string.Empty;
        var validation = isInstalled
            ? await ValidateLiveConfigurationAsync(cancellationToken)
            : new CaddyOperationResult(false, "Caddy is not installed on this LMS host yet.", []);
        if (isInstalled && importConfigured && !ManagedConfigurationIsInSync(await ReadTextOrDefaultAsync(ManagedConfigPath, cancellationToken), routes))
        {
            validation = new CaddyOperationResult(
                false,
                "The LMS managed Caddy include is out of sync with saved routes. Use Reload config to repair it.",
                validation.Logs);
        }

        return new CaddyIntegrationSnapshot(
            isInstalled,
            string.IsNullOrWhiteSpace(version) ? package?.Version ?? string.Empty : version,
            service?.IsActive == true,
            service?.IsEnabled == true,
            importConfigured,
            validation.Success,
            validation.Summary,
            MainConfigPath,
            ManagedConfigPath,
            routes);
    }

    public async Task<IReadOnlyList<CaddyProxyRouteDefinition>> ListRoutesAsync(CancellationToken cancellationToken = default) =>
        (await dbContext.CaddyProxyRoutes
            .AsNoTracking()
            .OrderBy(route => route.Name)
            .ToArrayAsync(cancellationToken))
        .Select(Map)
        .ToArray();

    public async Task<CaddyProxyRouteDefinition?> GetRouteAsync(Guid id, CancellationToken cancellationToken = default) =>
        MapOrNull(await dbContext.CaddyProxyRoutes
            .AsNoTracking()
            .SingleOrDefaultAsync(route => route.Id == id, cancellationToken));

    public async Task SaveRouteAsync(CaddyProxyRouteDefinition route, CancellationToken cancellationToken = default)
    {
        await EnsureInstalledAsync(cancellationToken);
        await using var transaction = await dbContext.Database.BeginTransactionAsync(cancellationToken);
        await EnsureNoPortForwardSourceConflictAsync(route, cancellationToken);
        // A long-lived editor may still track a superseded route. Read its revision
        // under the SQLite write transaction before applying any listener changes.
        var tracked = dbContext.CaddyProxyRoutes.Local.FirstOrDefault(item => item.Id == route.Id);
        if (tracked != null) dbContext.Entry(tracked).State = EntityState.Detached;
        var entity = await dbContext.CaddyProxyRoutes.SingleOrDefaultAsync(item => item.Id == route.Id, cancellationToken);
        if (route.ExpectedUpdatedAtUtc is { } expected && entity?.UpdatedAtUtc != expected)
            throw new InvalidOperationException("This Caddy route changed or was removed. Reopen the route before saving.");
        if (entity != null && RemovesGatewayListener(Map(entity), route) &&
            await dbContext.HomeLabInstallations.AsNoTracking()
                .AnyAsync(i => i.CaddyRouteId == route.Id && i.EdgeGatewayRouteId != null, cancellationToken))
            throw new InvalidOperationException($"Edge Gateway uses this Home Lab route. Keep the existing port forward on {entity.SourcePort} and retain 127.0.0.1 if selected, or remove external access in Home Lab first.");

        if (route.Kind == CaddyProxyRouteKind.PortForward)
        {
            var previous = entity?.RouteKind == (int)CaddyProxyRouteKind.PortForward && entity.SourcePort == route.SourcePort
                ? CaddyBindAddressFormatter.NormalizeMany(entity.SourceIp) : [];
            var requested = CaddyBindAddressFormatter.NormalizeMany(route.SourceIp);
            if (requested.Except(previous).Any())
            {
                ValidateNewListeners(requested, previous, route.SourcePort, LocalAddresses(),
                    IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners());
            }
        }
        if (entity is null)
        {
            dbContext.CaddyProxyRoutes.Add(Map(route));
        }
        else
        {
            Apply(entity, route);
        }

        await dbContext.SaveChangesAsync(cancellationToken);
        var previousMain = await ReadTextOrDefaultAsync(MainConfigPath, cancellationToken);
        var previousInclude = await ReadTextOrDefaultAsync(ManagedConfigPath, cancellationToken);
        try
        {
            await ApplyManagedConfigurationAsync(cancellationToken);
            await ReloadCaddyServiceAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        }
        catch
        {
            await transaction.RollbackAsync(CancellationToken.None);
            dbContext.ChangeTracker.Clear();
            var changedInclude = await ReadTextOrDefaultAsync(ManagedConfigPath, CancellationToken.None) != previousInclude;
            var changedMain = await ReadTextOrDefaultAsync(MainConfigPath, CancellationToken.None) != previousMain;
            if (changedInclude) await WriteTextAsync(ManagedConfigPath, previousInclude, CancellationToken.None);
            if (changedMain) await WriteTextAsync(MainConfigPath, previousMain, CancellationToken.None);
            if (changedInclude || changedMain) await ReloadCaddyServiceAsync(CancellationToken.None);
            throw;
        }
    }

    public async Task DeleteRouteAsync(Guid id, CancellationToken cancellationToken = default)
    {
        var entity = await dbContext.CaddyProxyRoutes.SingleOrDefaultAsync(route => route.Id == id, cancellationToken);
        if (entity is null)
        {
            return;
        }

        dbContext.CaddyProxyRoutes.Remove(entity);
        await dbContext.SaveChangesAsync(cancellationToken);

        var package = (await packageManagementService.InspectAsync([PackageName], cancellationToken)).FirstOrDefault();
        if (package?.IsInstalled == true)
        {
            await ApplyManagedConfigurationAsync(cancellationToken);
            await ReloadCaddyServiceAsync(cancellationToken);
        }
    }

    public async Task<CaddyOperationResult> CheckRouteAsync(Guid id, CancellationToken cancellationToken = default)
    {
        var route = await GetRouteAsync(id, cancellationToken);
        if (route is null)
        {
            return new CaddyOperationResult(false, "Caddy route is not saved in LMS.", [
                BuildLog(OperationLogLevel.Error, "Route is not present in the LMS database.")
            ]);
        }

        var logs = new List<OperationLogEntry>();
        var package = (await packageManagementService.InspectAsync([PackageName], cancellationToken)).FirstOrDefault();
        if (package?.IsInstalled != true)
        {
            logs.Add(BuildLog(OperationLogLevel.Error, "Caddy is not installed on this LMS host."));
            return BuildFailureResult(logs, "Caddy route check failed: Caddy is not installed.");
        }

        var services = await serviceManagementService.InspectAsync([ServiceName], cancellationToken);
        var service = services.FirstOrDefault();
        logs.Add(BuildLog(
            service?.IsActive == true ? OperationLogLevel.Success : OperationLogLevel.Error,
            service?.IsActive == true ? "Caddy service is active." : "Caddy service is not running."));

        var mainConfigText = await ReadTextOrDefaultAsync(MainConfigPath, cancellationToken);
        logs.Add(BuildLog(
            mainConfigText.Contains(ManagedImportLine, StringComparison.Ordinal) ? OperationLogLevel.Success : OperationLogLevel.Error,
            mainConfigText.Contains(ManagedImportLine, StringComparison.Ordinal)
                ? "Main Caddyfile imports the LMS managed include."
                : "Main Caddyfile does not import the LMS managed include."));

        var managedConfigText = await ReadTextOrDefaultAsync(ManagedConfigPath, cancellationToken);
        logs.Add(BuildLog(
            ManagedConfigurationContainsRoute(managedConfigText, route) ? OperationLogLevel.Success : OperationLogLevel.Error,
            ManagedConfigurationContainsRoute(managedConfigText, route)
                ? "Managed Caddy include contains this route."
                : "Managed Caddy include does not contain this route. Save or reload the route so LMS writes it to Caddy."));

        if (route.Kind == CaddyProxyRouteKind.PortForward)
        {
            var routeProbeStart = logs.Count;
            logs.Add(await CheckTcpEndpointAsync(
                "Destination target accepts TCP",
                route.DestinationIp,
                route.DestinationPort,
                cancellationToken));
            logs.Add(await CheckDestinationProtocolAsync(route, cancellationToken));

            var local = LocalAddresses();
            foreach (var address in CaddyBindAddressFormatter.NormalizeMany(route.SourceIp))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var ip = IPAddress.Parse(address);
                if (CaddyBindAddressFormatter.IsAnyAddressList(address)) ip = IPAddress.Loopback;
                if (!IPAddress.IsLoopback(ip) && !local.Contains(ip))
                {
                    logs.Add(BuildLog(OperationLogLevel.Error, $"{address} is no longer active on this server."));
                    continue;
                }
                logs.Add(await CheckTcpEndpointAsync("Source listener accepts TCP", ip.ToString(), route.SourcePort, cancellationToken));
            }

            logs.Add(await CheckListenerSnapshotAsync(route, cancellationToken));

            var portForwardWorks = logs
                .Skip(routeProbeStart)
                .All(log => log.Level != OperationLogLevel.Error);
            var validation = await ValidateLiveConfigurationAsync(cancellationToken);
            logs.AddRange(portForwardWorks
                ? validation.Logs.Select(DowngradeValidationLogsForWorkingPortForward)
                : validation.Logs);

            if (portForwardWorks)
            {
                logs = logs
                    .Select(DowngradeSoftConfigurationErrorForWorkingPortForward)
                    .ToList();
            }
        }
        else
        {
            var validation = await ValidateLiveConfigurationAsync(cancellationToken);
            logs.AddRange(validation.Logs);
            if (route.EnableTls && route.KeyExchangePolicy != HybridKeyExchangePolicy.SystemDefault)
                logs.Add(await HybridTlsProbe.VerifyAsync(commandRunner, "127.0.0.1", 443, route.Hostname, cancellationToken));
        }

        var failed = logs.FirstOrDefault(log => log.Level == OperationLogLevel.Error);
        return failed is null
            ? new CaddyOperationResult(true, route.Kind == CaddyProxyRouteKind.PortForward ? "Port forward is working." : "Caddy route check passed.", logs)
            : BuildFailureResult(logs, $"Caddy route check found a problem: {failed.Message}");
    }

    public async Task<CaddyOperationResult> InstallAsync(CancellationToken cancellationToken = default)
    {
        var logs = new List<OperationLogEntry>();
        var setupTool = Path.Combine(AppContext.BaseDirectory, "tools", "linux-made-sane-caddy-setup");
        if (File.Exists(setupTool))
        {
            // A package transaction must finish or roll back even if the browser disconnects.
            var setup = await commandRunner.RunAsync(new LinuxCommandRequest(
                "bash", [setupTool], true, TimeSpan.FromMinutes(10),
                "Upgrade Caddy for On-Demand App source binding, preserving existing routes"),
                dryRun: false, CancellationToken.None);
            logs.Add(Map(setup, "Prepare Caddy source-address support"));
            if (setup.ExitCode != 0)
                return BuildFailureResult(logs, "Caddy upgrade failed; see the operation log. Existing LMS routes were retained.");
        }
        logs.AddRange(await packageManagementService.ApplyActionsAsync(
            [
                new PackageAction(
                    PackageActionKind.Install,
                    PackageName,
                    "Install Caddy reverse proxy on the LMS host.",
                    false,
                    "sudo apt-get update && sudo apt-get install -y caddy")
            ],
            dryRun: false,
            cancellationToken));

        if (logs.Any(log => log.Level == OperationLogLevel.Error))
        {
            return BuildFailureResult(logs, "Caddy install failed.");
        }

        await ApplyManagedConfigurationAsync(cancellationToken);
        logs.AddRange(await serviceManagementService.ApplyActionsAsync(
            [
                new ServiceAction(ServiceActionKind.Enable, ServiceName, "Enable Caddy at boot.", false, "sudo systemctl enable caddy"),
                new ServiceAction(ServiceActionKind.Start, ServiceName, "Start Caddy now.", false, "sudo systemctl start caddy")
            ],
            dryRun: false,
            cancellationToken));

        return BuildResult(logs, "Installed and started Caddy.");
    }

    public async Task<CaddyOperationResult> ReloadAsync(CancellationToken cancellationToken = default)
    {
        await EnsureInstalledAsync(cancellationToken);
        await ApplyManagedConfigurationAsync(cancellationToken);

        var result = await commandRunner.RunAsync(
            new LinuxCommandRequest(
                "systemctl",
                ["reload", ServiceName],
                true,
                TimeSpan.FromMinutes(1),
                "Reload Caddy service"),
            dryRun: false,
            cancellationToken);

        var log = Map(result, "Reload Caddy");
        return result.ExitCode == 0
            ? new CaddyOperationResult(true, "Reloaded Caddy.", [log])
            : BuildFailureResult([log], "Caddy reload failed.");
    }

    public async Task<CaddyOperationResult> RestartAsync(CancellationToken cancellationToken = default)
    {
        await EnsureInstalledAsync(cancellationToken);
        await ApplyManagedConfigurationAsync(cancellationToken);

        var logs = await serviceManagementService.ApplyActionsAsync(
            [new ServiceAction(ServiceActionKind.Restart, ServiceName, "Restart Caddy now.", false, "sudo systemctl restart caddy")],
            dryRun: false,
            cancellationToken);

        return BuildResult(logs, "Restarted Caddy.");
    }

    private async Task ApplyManagedConfigurationAsync(CancellationToken cancellationToken)
    {
        var routes = await dbContext.CaddyProxyRoutes
            .AsNoTracking()
            .OrderBy(route => route.Name)
            .ThenBy(route => route.Hostname)
            .ToArrayAsync(cancellationToken);
        var mappedRoutes = routes.Select(Map).ToArray();
        EnsureManagedRoutesAreRenderable(mappedRoutes);

        var liveMainText = await ReadTextOrDefaultAsync(MainConfigPath, cancellationToken);
        var liveManagedText = RenderManagedConfiguration(mappedRoutes);

        var tempDirectory = CreateTemporaryDirectory();
        try
        {
            var tempMainConfigPath = Path.Combine(tempDirectory, Path.GetFileName(MainConfigPath));
            var tempManagedConfigPath = Path.Combine(tempDirectory, Path.GetFileName(ManagedConfigPath));

            await File.WriteAllTextAsync(tempManagedConfigPath, liveManagedText, cancellationToken);
            await File.WriteAllTextAsync(
                tempMainConfigPath,
                EnsureManagedImport(liveMainText, tempManagedConfigPath),
                cancellationToken);

            await ValidateConfigurationAsync(tempMainConfigPath, cancellationToken);
            await EnsureDirectoryAsync(ManagedRootDirectory, cancellationToken);
            await WriteTextAsync(ManagedConfigPath, liveManagedText, cancellationToken);
            await WriteTextAsync(MainConfigPath, EnsureManagedImport(liveMainText, ManagedConfigPath), cancellationToken);
        }
        finally
        {
            if (Directory.Exists(tempDirectory))
            {
                Directory.Delete(tempDirectory, recursive: true);
            }
        }
    }

    private async Task EnsureInstalledAsync(CancellationToken cancellationToken)
    {
        var package = (await packageManagementService.InspectAsync([PackageName], cancellationToken)).FirstOrDefault();
        if (package?.IsInstalled == true)
        {
            return;
        }

        throw new InvalidOperationException("Caddy is not installed on this LMS host yet.");
    }

    internal static bool RemovesGatewayListener(CaddyProxyRouteDefinition saved, CaddyProxyRouteDefinition requested)
    {
        // Home Lab registers the primary Edge Gateway target at 127.0.0.1.
        static bool AcceptsGateway(string addresses) => CaddyBindAddressFormatter.IsAnyAddressList(addresses)
            || CaddyBindAddressFormatter.NormalizeMany(addresses).Contains("127.0.0.1");
        return saved.Kind == CaddyProxyRouteKind.PortForward &&
            (requested.Kind != saved.Kind || requested.SourcePort != saved.SourcePort ||
             AcceptsGateway(saved.SourceIp) && !AcceptsGateway(requested.SourceIp));
    }

    private static HashSet<IPAddress> LocalAddresses() => NetworkInterface.GetAllNetworkInterfaces()
        .Where(n => n.OperationalStatus == OperationalStatus.Up)
        .SelectMany(n => n.GetIPProperties().UnicastAddresses.Select(a => a.Address)).ToHashSet();

    // Caddy validate checks syntax but does not try to bind sockets. Reload and
    // rollback remain authoritative if a listener changes after this snapshot.
    internal static void ValidateNewListeners(IReadOnlyList<string> requested, IReadOnlyList<string> previous,
        int port, HashSet<IPAddress> local, IReadOnlyList<IPEndPoint> sockets)
    {
        foreach (var host in requested.Except(previous))
        {
            var ip = IPAddress.Parse(host);
            var any = CaddyBindAddressFormatter.IsAnyAddressList(host);
            if (!any && !IPAddress.IsLoopback(ip) && !local.Contains(ip))
                throw new InvalidOperationException($"{host} is no longer active on this server. Reconnect the interface or choose another address.");
            foreach (var socket in sockets.Where(s => s.Port == port))
            {
                var address = socket.Address.ToString();
                var wildcard = CaddyBindAddressFormatter.IsAnyAddressList(address);
                if (previous.Contains(address) || wildcard && previous.Any(CaddyBindAddressFormatter.IsAnyAddressList)) continue;
                if (any || ip.Equals(socket.Address) || wildcard)
                    throw new InvalidOperationException($"TCP port {port} is already in use on {address}. Choose a different port or address.");
            }
        }
    }

    private async Task EnsureNoPortForwardSourceConflictAsync(
        CaddyProxyRouteDefinition route,
        CancellationToken cancellationToken)
    {
        if (route.Kind != CaddyProxyRouteKind.PortForward)
        {
            return;
        }

        var sourcePort = Math.Clamp(route.SourcePort, 1, 65535);
        var routeSources = CaddyBindAddressFormatter.NormalizeMany(route.SourceIp);
        var existingRoutes = await dbContext.CaddyProxyRoutes
            .AsNoTracking()
            .Where(item => item.RouteKind == (int)CaddyProxyRouteKind.PortForward &&
                           item.SourcePort == sourcePort &&
                           item.Id != route.Id)
            .ToArrayAsync(cancellationToken);

        foreach (var existingRoute in existingRoutes)
        {
            var existingDefinition = Map(existingRoute);
            if (!PortForwardTargetsMatch(route, existingDefinition))
            {
                throw new InvalidOperationException(
                    $"Source port {sourcePort} is already managed by `{existingRoute.Name}` for {FormatPortForwardTarget(existingDefinition)}. Caddy can safely use one destination per source port; use a different source port or edit the existing route.");
            }

            var existingSources = CaddyBindAddressFormatter.NormalizeMany(existingRoute.SourceIp);
            if (!SourceBindingsOverlap(routeSources, existingSources))
            {
                continue;
            }

            throw new InvalidOperationException(
                $"Source {CaddyBindAddressFormatter.FormatEndpointLabel(route.SourceIp, sourcePort)} conflicts with existing route `{existingRoute.Name}` ({CaddyBindAddressFormatter.FormatEndpointLabel(existingRoute.SourceIp, existingRoute.SourcePort)}). Pick another source IP or port.");
        }
    }

    private async Task<string> GetInstalledVersionAsync(CancellationToken cancellationToken)
    {
        var result = await commandRunner.RunAsync(
            new LinuxCommandRequest(
                "caddy",
                ["version"],
                false,
                TimeSpan.FromSeconds(15),
                "Inspect Caddy version")
            {
                IsOptionalExternalTool = true
            },
            dryRun: false,
            cancellationToken);

        return result.ExitCode == 0
            ? result.StandardOutput.Trim()
            : string.Empty;
    }

    private async Task<CaddyOperationResult> ValidateLiveConfigurationAsync(CancellationToken cancellationToken)
    {
        if (!File.Exists(MainConfigPath))
        {
            return new CaddyOperationResult(false, "Caddy is installed, but /etc/caddy/Caddyfile does not exist yet.", []);
        }

        var result = await commandRunner.RunAsync(
            new LinuxCommandRequest(
                "caddy",
                ["validate", "--config", MainConfigPath, "--adapter", "caddyfile"],
                false,
                TimeSpan.FromSeconds(20),
                "Validate live Caddy configuration")
            {
                IsOptionalExternalTool = true
            },
            dryRun: false,
            cancellationToken);

        if (result.ExitCode == 0)
        {
            return new CaddyOperationResult(true, "Caddy configuration validates cleanly.", [Map(result, "Validate Caddy configuration")]);
        }

        return BuildFailureResult([Map(result, "Validate Caddy configuration")],
            FirstCaddyProblemLine(result.StandardError, result.StandardOutput) ?? "Caddy configuration is not valid.");
    }

    private async Task ValidateConfigurationAsync(string mainConfigPath, CancellationToken cancellationToken)
    {
        var result = await commandRunner.RunAsync(
            new LinuxCommandRequest(
                "caddy",
                ["validate", "--config", mainConfigPath, "--adapter", "caddyfile"],
                false,
                TimeSpan.FromSeconds(20),
                "Validate staged Caddy configuration")
            {
                IsOptionalExternalTool = true
            },
            dryRun: false,
            cancellationToken);

        if (result.ExitCode == 0)
        {
            return;
        }

        throw new InvalidOperationException(
            FirstCaddyProblemLine(result.StandardError, result.StandardOutput) ?? "Caddy rejected the staged configuration.");
    }

    internal static string RenderManagedConfiguration(IReadOnlyList<CaddyProxyRouteDefinition> routes)
    {
        var builder = new StringBuilder();
        builder.AppendLine("# Managed by Linux Made Sane");
        builder.AppendLine("# Edit routes in LMS, not in this generated file.");
        builder.AppendLine();

        foreach (var route in routes.Where(route => route.Kind != CaddyProxyRouteKind.PortForward))
        {
            builder.AppendLine($"# Route: {route.Name}");
            if (!string.IsNullOrWhiteSpace(route.Description))
            {
                builder.AppendLine($"# {SanitizeComment(route.Description)}");
            }

            var address = route.EnableTls ? route.Hostname : $"http://{route.Hostname}";
            builder.AppendLine($"{address} {{");
            builder.Append(CaddyHybridTls.Directive(route.KeyExchangePolicy));
            builder.AppendLine("    encode zstd gzip");
            builder.AppendLine($"    reverse_proxy {route.UpstreamUrl}");
            builder.AppendLine("}");

            builder.AppendLine();
        }

        foreach (var group in BuildPortForwardRenderGroups(routes))
        {
            foreach (var route in group.Routes)
            {
                builder.AppendLine($"# Route: {route.Name}");
                if (!string.IsNullOrWhiteSpace(route.Description))
                {
                    builder.AppendLine($"# {SanitizeComment(route.Description)}");
                }
            }

            builder.Append(RenderPortForwardBlock(
                group.SourceIp,
                group.SourcePort,
                group.DestinationIp,
                group.DestinationPort,
                group.DestinationScheme,
                group.RewriteSecureCookiesForHttp));
            builder.AppendLine();
        }

        return builder.ToString();
    }

    private static void EnsureManagedRoutesAreRenderable(IReadOnlyList<CaddyProxyRouteDefinition> routes)
    {
        var conflict = routes
            .Where(route => route.Kind == CaddyProxyRouteKind.PortForward)
            .GroupBy(route => Math.Clamp(route.SourcePort, 1, 65535))
            .Select(group => new
            {
                SourcePort = group.Key,
                TargetGroups = group
                    .GroupBy(BuildPortForwardRenderKey)
                    .Select(targetGroup => targetGroup.OrderBy(route => route.Name, StringComparer.OrdinalIgnoreCase).ToArray())
                    .ToArray()
            })
            .FirstOrDefault(group => group.TargetGroups.Length > 1);

        if (conflict is null)
        {
            return;
        }

        var first = conflict.TargetGroups[0][0];
        var second = conflict.TargetGroups[1][0];
        throw new InvalidOperationException(
            $"Source port {conflict.SourcePort} has multiple destinations (`{first.Name}` -> {FormatPortForwardTarget(first)}, `{second.Name}` -> {FormatPortForwardTarget(second)}). Use one route with multiple source IPs, or give one route a different source port.");
    }

    private static IReadOnlyList<PortForwardRenderGroup> BuildPortForwardRenderGroups(IReadOnlyList<CaddyProxyRouteDefinition> routes) =>
        routes
            .Where(route => route.Kind == CaddyProxyRouteKind.PortForward)
            .GroupBy(BuildPortForwardRenderKey)
            .OrderBy(group => group.Key.SourcePort)
            .ThenBy(group => group.Key.DestinationScheme)
            .ThenBy(group => group.Key.DestinationIp, StringComparer.OrdinalIgnoreCase)
            .ThenBy(group => group.Key.DestinationPort)
            .Select(group =>
            {
                var orderedRoutes = group
                    .OrderBy(route => route.Name, StringComparer.OrdinalIgnoreCase)
                    .ToArray();
                return new PortForwardRenderGroup(
                    group.Key.SourcePort,
                    MergeSourceIps(orderedRoutes.Select(route => route.SourceIp)),
                    group.Key.DestinationIp,
                    group.Key.DestinationPort,
                    group.Key.DestinationScheme,
                    orderedRoutes.Any(route => route.RewriteSecureCookiesForHttp),
                    orderedRoutes);
            })
            .ToArray();

    private static PortForwardRenderKey BuildPortForwardRenderKey(CaddyProxyRouteDefinition route) =>
        new(
            Math.Clamp(route.SourcePort, 1, 65535),
            NormalizeTargetHost(route.DestinationIp),
            Math.Clamp(route.DestinationPort, 1, 65535),
            route.DestinationScheme);

    private static string MergeSourceIps(IEnumerable<string> sourceIpValues) =>
        CaddyBindAddressFormatter.NormalizeCsv(string.Join(", ", sourceIpValues));

    private static bool ManagedConfigurationIsInSync(
        string currentManagedConfigText,
        IReadOnlyList<CaddyProxyRouteDefinition> routes) =>
        NormalizeGeneratedConfig(currentManagedConfigText) == NormalizeGeneratedConfig(RenderManagedConfiguration(routes));

    private static string NormalizeGeneratedConfig(string value) =>
        (value ?? string.Empty).Replace("\r\n", "\n").TrimEnd();

    private static string RenderPortForwardBlock(CaddyProxyRouteDefinition route) =>
        RenderPortForwardBlock(
            route.SourceIp,
            route.SourcePort,
            route.DestinationIp,
            route.DestinationPort,
            route.DestinationScheme,
            route.RewriteSecureCookiesForHttp);

    private static string RenderPortForwardBlock(
        string sourceIpValue,
        int sourcePort,
        string destinationIp,
        int destinationPort,
        CaddyProxyTargetScheme destinationScheme,
        bool rewriteSecureCookiesForHttp)
    {
        var builder = new StringBuilder();
        var listenPort = Math.Clamp(sourcePort, 1, 65535);
        var sourceIp = CaddyBindAddressFormatter.NormalizeCsv(sourceIpValue);
        var targetUrl = BuildPortForwardTargetUrl(destinationIp, destinationPort, destinationScheme);

        builder.AppendLine($"http://:{listenPort} {{");
        if (!CaddyBindAddressFormatter.IsAnyAddressList(sourceIp))
        {
            builder.AppendLine($"    bind {CaddyBindAddressFormatter.ToCaddyBindArguments(sourceIp)}");
        }

        builder.AppendLine("    encode zstd gzip");
        if (destinationScheme == CaddyProxyTargetScheme.Https || rewriteSecureCookiesForHttp)
        {
            builder.AppendLine($"    reverse_proxy {targetUrl} {{");
            builder.AppendLine("        flush_interval -1");
            if (rewriteSecureCookiesForHttp)
            {
                builder.AppendLine("        header_down Set-Cookie \"Secure; SameSite=None\" \"SameSite=Lax\"");
            }
            if (destinationScheme == CaddyProxyTargetScheme.Https)
            {
                builder.AppendLine("        transport http {");
                builder.AppendLine("            tls_insecure_skip_verify");
                builder.AppendLine("        }");
            }
            builder.AppendLine("    }");
        }
        else
        {
            builder.AppendLine($"    reverse_proxy {targetUrl} {{");
            builder.AppendLine("        flush_interval -1");
            builder.AppendLine("    }");
        }

        builder.AppendLine("}");
        return builder.ToString();
    }

    internal static string EnsureManagedImport(string currentText, string importPath)
    {
        var currentWithoutPackagedDefault = CaddyMainConfigSanitizer.RemovePackagedDefaultSite(currentText ?? string.Empty);
        var cleanedLines = currentWithoutPackagedDefault
            .Replace("\r\n", "\n", StringComparison.Ordinal)
            .Replace('\r', '\n')
            .Split('\n')
            .Where(static line => !IsReverseProxyImportOrHeading(line))
            .Select(static line => line.TrimEnd())
            .ToList();

        while (cleanedLines.Count > 0 && string.IsNullOrWhiteSpace(cleanedLines[^1]))
        {
            cleanedLines.RemoveAt(cleanedLines.Count - 1);
        }

        var importLine = $"import {importPath}";
        if (cleanedLines.Count == 0)
        {
            return $"# Managed by Linux Made Sane{Environment.NewLine}{importLine}{Environment.NewLine}";
        }

        cleanedLines.Add(string.Empty);
        cleanedLines.Add("# Linux Made Sane managed reverse proxies");
        cleanedLines.Add(importLine);
        cleanedLines.Add(string.Empty);
        return string.Join(Environment.NewLine, cleanedLines);
    }

    private static bool IsReverseProxyImportOrHeading(string line)
    {
        var trimmed = line.Trim();
        var normalized = trimmed.Replace('\\', '/');
        return trimmed.Equals("# Linux Made Sane managed reverse proxies", StringComparison.Ordinal) ||
               trimmed.Equals(ManagedImportLine, StringComparison.Ordinal) ||
               (normalized.StartsWith("import ", StringComparison.Ordinal) &&
                normalized.EndsWith("/reverse-proxies.caddy", StringComparison.Ordinal));
    }

    private async Task<string> ReadTextOrDefaultAsync(string path, CancellationToken cancellationToken)
    {
        if (File.Exists(path))
        {
            return await File.ReadAllTextAsync(path, cancellationToken);
        }

        return string.Empty;
    }

    private async Task EnsureDirectoryAsync(string path, CancellationToken cancellationToken)
    {
        try
        {
            Directory.CreateDirectory(path);
            return;
        }
        catch (UnauthorizedAccessException)
        {
        }
        catch (IOException)
        {
        }

        await RunRequiredCommandAsync(
            "install",
            ["-d", "-m", "0755", path],
            $"Create directory {path}",
            cancellationToken);
    }

    private async Task ReloadCaddyServiceAsync(CancellationToken cancellationToken)
    {
        var result = await commandRunner.RunAsync(
            new LinuxCommandRequest(
                "systemctl",
                ["reload", ServiceName],
                true,
                TimeSpan.FromMinutes(1),
                "Reload Caddy after writing LMS routes"),
            dryRun: false,
            cancellationToken);

        if (result.ExitCode == 0)
        {
            return;
        }

        throw new InvalidOperationException(
            $"Caddy config was written, but Caddy did not reload: {FirstCaddyProblemLine(result.StandardError, result.StandardOutput) ?? $"exit code {result.ExitCode}"}");
    }

    private async Task WriteTextAsync(string path, string content, CancellationToken cancellationToken)
    {
        var directoryPath = Path.GetDirectoryName(path);
        if (!string.IsNullOrWhiteSpace(directoryPath))
        {
            try
            {
                Directory.CreateDirectory(directoryPath);
            }
            catch (UnauthorizedAccessException)
            {
            }
            catch (IOException)
            {
            }
        }

        try
        {
            await File.WriteAllTextAsync(path, content, cancellationToken);
            return;
        }
        catch (UnauthorizedAccessException)
        {
        }
        catch (DirectoryNotFoundException)
        {
        }
        catch (IOException)
        {
        }

        var temporaryFilePath = Path.Combine(CreateTemporaryDirectory(), Path.GetRandomFileName());
        try
        {
            await File.WriteAllTextAsync(temporaryFilePath, content, cancellationToken);
            await RunRequiredCommandAsync(
                "install",
                ["-D", "-m", "0644", temporaryFilePath, path],
                $"Write Caddy configuration {path}",
                cancellationToken);
        }
        finally
        {
            var tempDirectory = Path.GetDirectoryName(temporaryFilePath);
            if (File.Exists(temporaryFilePath))
            {
                File.Delete(temporaryFilePath);
            }

            if (!string.IsNullOrWhiteSpace(tempDirectory) && Directory.Exists(tempDirectory))
            {
                Directory.Delete(tempDirectory, recursive: true);
            }
        }
    }

    private async Task RunRequiredCommandAsync(
        string fileName,
        IReadOnlyList<string> arguments,
        string description,
        CancellationToken cancellationToken)
    {
        var result = await commandRunner.RunAsync(
            new LinuxCommandRequest(fileName, arguments, true, TimeSpan.FromMinutes(1), description),
            dryRun: false,
            cancellationToken);

        if (result.ExitCode == 0)
        {
            return;
        }

        throw new InvalidOperationException(
            $"{description} failed: {FirstNonEmptyLine(result.StandardError, result.StandardOutput) ?? $"exit code {result.ExitCode}"}");
    }

    private static string CreateTemporaryDirectory()
    {
        var path = Path.Combine(Path.GetTempPath(), $"lms-caddy-{Guid.NewGuid():N}");
        Directory.CreateDirectory(path);
        return path;
    }

    private static OperationLogEntry Map(LinuxCommandResult result, string message) =>
        new(
            result.CompletedAt,
            result.ExitCode == 0 ? OperationLogLevel.Success : OperationLogLevel.Error,
            message,
            result.CommandText,
            result.ExitCode,
            result.StandardOutput,
            result.StandardError);

    private static CaddyProxyRouteDefinition Map(CaddyProxyRouteEntity entity) =>
        new(
            entity.Id,
            entity.Name,
            entity.Hostname,
            entity.UpstreamUrl,
            entity.Description,
            entity.EnableTls,
            entity.CreatedAtUtc,
            entity.UpdatedAtUtc,
            (CaddyProxyRouteKind)entity.RouteKind,
            entity.SourceIp,
            entity.SourcePort,
            entity.DestinationIp,
            entity.DestinationPort,
            (CaddyProxyTargetScheme)entity.DestinationScheme,
            entity.RewriteSecureCookiesForHttp,
            (HybridKeyExchangePolicy)entity.KeyExchangePolicy);

    private static CaddyProxyRouteDefinition? MapOrNull(CaddyProxyRouteEntity? entity) =>
        entity is null ? null : Map(entity);

    private static CaddyProxyRouteEntity Map(CaddyProxyRouteDefinition route) =>
        new()
        {
            Id = route.Id,
            RouteKind = (int)route.Kind,
            Name = route.Name,
            Hostname = route.Hostname,
            UpstreamUrl = route.UpstreamUrl,
            SourceIp = route.SourceIp,
            SourcePort = route.SourcePort,
            DestinationIp = route.DestinationIp,
            DestinationPort = route.DestinationPort,
            DestinationScheme = (int)route.DestinationScheme,
            RewriteSecureCookiesForHttp = route.RewriteSecureCookiesForHttp,
            Description = route.Description,
            EnableTls = route.EnableTls,
            KeyExchangePolicy = (int)route.KeyExchangePolicy,
            CreatedAtUtc = route.CreatedAtUtc,
            UpdatedAtUtc = route.UpdatedAtUtc
        };

    private static void Apply(CaddyProxyRouteEntity entity, CaddyProxyRouteDefinition route)
    {
        entity.RouteKind = (int)route.Kind;
        entity.Name = route.Name;
        entity.Hostname = route.Hostname;
        entity.UpstreamUrl = route.UpstreamUrl;
        entity.SourceIp = route.SourceIp;
        entity.SourcePort = route.SourcePort;
        entity.DestinationIp = route.DestinationIp;
        entity.DestinationPort = route.DestinationPort;
        entity.DestinationScheme = (int)route.DestinationScheme;
        entity.RewriteSecureCookiesForHttp = route.RewriteSecureCookiesForHttp;
        entity.Description = route.Description;
        entity.EnableTls = route.EnableTls;
        entity.KeyExchangePolicy = (int)route.KeyExchangePolicy;
        entity.CreatedAtUtc = route.CreatedAtUtc;
        entity.UpdatedAtUtc = route.UpdatedAtUtc;
    }

    private async Task<OperationLogEntry> CheckTcpEndpointAsync(
        string label,
        string host,
        int port,
        CancellationToken cancellationToken)
    {
        var normalizedHost = NormalizeConnectHost(host);
        var normalizedPort = Math.Clamp(port, 1, 65535);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(3));

        try
        {
            using var client = new TcpClient();
            await client.ConnectAsync(normalizedHost, normalizedPort, timeout.Token);
            return BuildLog(OperationLogLevel.Success, $"{label}: {FormatEndpoint(normalizedHost, normalizedPort)}.");
        }
        catch (Exception exception) when (exception is SocketException or OperationCanceledException or IOException)
        {
            return BuildLog(
                OperationLogLevel.Error,
                $"{label} failed: {FormatEndpoint(normalizedHost, normalizedPort)} is not reachable.",
                standardError: exception.Message);
        }
    }

    private async Task<OperationLogEntry> CheckDestinationProtocolAsync(
        CaddyProxyRouteDefinition route,
        CancellationToken cancellationToken)
    {
        var configuredScheme = route.DestinationScheme == CaddyProxyTargetScheme.Https ? "https" : "http";
        var alternateScheme = configuredScheme == "https" ? "http" : "https";
        var configuredProbe = await ProbeHttpAsync(configuredScheme, route.DestinationIp, route.DestinationPort, cancellationToken);
        if (configuredProbe.Success)
        {
            return BuildLog(
                OperationLogLevel.Success,
                $"Destination responds over {configuredScheme.ToUpperInvariant()} at {configuredProbe.Url}.",
                standardOutput: configuredProbe.Summary);
        }

        var alternateProbe = await ProbeHttpAsync(alternateScheme, route.DestinationIp, route.DestinationPort, cancellationToken);
        if (alternateProbe.Success)
        {
            return BuildLog(
                OperationLogLevel.Error,
                $"Destination is {alternateScheme.ToUpperInvariant()}, but this route is configured for {configuredScheme.ToUpperInvariant()}. Edit the route destination scheme to {alternateScheme.ToUpperInvariant()}.",
                standardError: configuredProbe.Summary);
        }

        return BuildLog(
            OperationLogLevel.Error,
            $"Destination did not respond as HTTP or HTTPS at {route.DestinationIp}:{Math.Clamp(route.DestinationPort, 1, 65535)}.",
            standardError: $"Configured {configuredScheme}: {configuredProbe.Summary}{Environment.NewLine}Alternate {alternateScheme}: {alternateProbe.Summary}");
    }

    private static async Task<HttpProbeResult> ProbeHttpAsync(
        string scheme,
        string host,
        int port,
        CancellationToken cancellationToken)
    {
        var normalizedHost = NormalizeConnectHost(host);
        var normalizedPort = Math.Clamp(port, 1, 65535);
        var url = $"{scheme}://{FormatHostForUri(normalizedHost)}:{normalizedPort}/";
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        using var handler = new HttpClientHandler
        {
            ServerCertificateCustomValidationCallback = HttpClientHandler.DangerousAcceptAnyServerCertificateValidator
        };
        using var client = new HttpClient(handler)
        {
            Timeout = TimeSpan.FromSeconds(5)
        };

        try
        {
            using var response = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            return new HttpProbeResult(true, url, $"HTTP {(int)response.StatusCode} {response.ReasonPhrase}".TrimEnd());
        }
        catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException or IOException)
        {
            return new HttpProbeResult(false, url, exception.Message);
        }
    }

    private async Task<OperationLogEntry> CheckListenerSnapshotAsync(
        CaddyProxyRouteDefinition route,
        CancellationToken cancellationToken)
    {
        var result = await commandRunner.RunAsync(
            new LinuxCommandRequest(
                "ss",
                ["-H", "-ltn"],
                false,
                TimeSpan.FromSeconds(10),
                "Inspect listening TCP sockets")
            {
                IsOptionalExternalTool = true
            },
            dryRun: false,
            cancellationToken);

        if (result.ExitCode != 0)
        {
            return new OperationLogEntry(
                result.CompletedAt,
                OperationLogLevel.Warning,
                "Could not inspect listening sockets with ss.",
                result.CommandText,
                result.ExitCode,
                result.StandardOutput,
                result.StandardError);
        }

        var expectedPort = Math.Clamp(route.SourcePort, 1, 65535);
        var actual = ListeningAddresses(result.StandardOutput, expectedPort);
        var missing = CaddyBindAddressFormatter.NormalizeMany(route.SourceIp).Where(host =>
            CaddyBindAddressFormatter.IsAnyAddressList(host)
                ? !actual.Any(CaddyBindAddressFormatter.IsAnyAddressList)
                : !actual.Contains(host)).ToArray();
        return new OperationLogEntry(
            result.CompletedAt,
            missing.Length == 0 ? OperationLogLevel.Success : OperationLogLevel.Error,
            missing.Length == 0
                ? $"Found listening sockets for {CaddyBindAddressFormatter.FormatEndpointLabel(route.SourceIp, expectedPort)}."
                : $"No matching TCP listener on port {expectedPort} for {string.Join(", ", missing)}.",
            result.CommandText,
            result.ExitCode,
            string.Join(", ", actual),
            missing.Length == 0 ? null : "Check each selected interface and the Caddy service.");
    }

    internal static HashSet<string> ListeningAddresses(string output, int port)
    {
        var addresses = new HashSet<string>();
        foreach (var line in output.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var fields = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (fields.Length < 4 || fields[0] != "LISTEN") continue;
            var endpoint = fields[3];
            if (endpoint == $"*:{port}") addresses.Add("0.0.0.0");
            else if (IPEndPoint.TryParse(endpoint, out var parsed) && parsed.Port == port)
                addresses.Add(parsed.Address.ToString());
        }
        return addresses;
    }

    private static bool ManagedConfigurationContainsRoute(string managedConfigText, CaddyProxyRouteDefinition route) =>
        managedConfigText.Contains($"# Route: {SanitizeComment(route.Name)}", StringComparison.Ordinal) &&
        managedConfigText.Contains(route.Kind == CaddyProxyRouteKind.PortForward
            ? $"http://:{Math.Clamp(route.SourcePort, 1, 65535)}"
            : route.EnableTls ? route.Hostname : $"http://{route.Hostname}", StringComparison.Ordinal);

    private static bool SourceBindingsOverlap(IReadOnlyList<string> left, IReadOnlyList<string> right)
    {
        if (left.Any(CaddyBindAddressFormatter.IsAnyAddressList) ||
            right.Any(CaddyBindAddressFormatter.IsAnyAddressList))
        {
            return true;
        }

        return left.Intersect(right, StringComparer.OrdinalIgnoreCase).Any();
    }

    private static bool PortForwardTargetsMatch(CaddyProxyRouteDefinition left, CaddyProxyRouteDefinition right) =>
        left.DestinationScheme == right.DestinationScheme &&
        Math.Clamp(left.DestinationPort, 1, 65535) == Math.Clamp(right.DestinationPort, 1, 65535) &&
        string.Equals(NormalizeTargetHost(left.DestinationIp), NormalizeTargetHost(right.DestinationIp), StringComparison.OrdinalIgnoreCase);

    private static string FormatPortForwardTarget(CaddyProxyRouteDefinition route) =>
        BuildPortForwardTargetUrl(route.DestinationIp, route.DestinationPort, route.DestinationScheme);

    private static string NormalizeTargetHost(string host)
    {
        var normalized = (host ?? string.Empty).Trim().Trim('[', ']');
        if (IPAddress.TryParse(normalized, out var address))
        {
            return address.IsIPv4MappedToIPv6 ? address.MapToIPv4().ToString() : address.ToString();
        }

        return normalized;
    }

    private static string NormalizeConnectHost(string host)
    {
        var normalized = (host ?? string.Empty).Trim().Trim('[', ']');
        if (string.IsNullOrWhiteSpace(normalized) ||
            normalized.Equals("*", StringComparison.OrdinalIgnoreCase) ||
            normalized.Equals("0.0.0.0", StringComparison.OrdinalIgnoreCase) ||
            normalized.Equals("::", StringComparison.OrdinalIgnoreCase))
        {
            return "127.0.0.1";
        }

        return normalized;
    }

    private static string FormatEndpoint(string host, int port) =>
        IPAddress.TryParse(host, out var address) && address.AddressFamily == AddressFamily.InterNetworkV6
            ? $"[{address}]:{port}"
            : $"{host}:{port}";

    private static OperationLogEntry BuildLog(
        OperationLogLevel level,
        string message,
        string? commandText = null,
        int? exitCode = null,
        string? standardOutput = null,
        string? standardError = null) =>
        new(DateTimeOffset.Now, level, message, commandText, exitCode, standardOutput, standardError);

    private sealed record HttpProbeResult(bool Success, string Url, string Summary);

    private static CaddyOperationResult BuildResult(IReadOnlyList<OperationLogEntry> logs, string successSummary)
    {
        var failed = logs.FirstOrDefault(log => log.Level == OperationLogLevel.Error);
        return failed is null
            ? new CaddyOperationResult(true, successSummary, logs)
            : BuildFailureResult(logs, failed.Message);
    }

    private static CaddyOperationResult BuildFailureResult(IReadOnlyList<OperationLogEntry> logs, string summary) =>
        new(false, summary, logs);

    private static string? FirstNonEmptyLine(params string[] values) =>
        values
            .SelectMany(value => value.Split('\n'))
            .Select(line => line.Trim())
            .FirstOrDefault(line => !string.IsNullOrWhiteSpace(line));

    private static string? FirstCaddyProblemLine(params string[] values)
    {
        var fallback = string.Empty;
        foreach (var line in values
                     .SelectMany(value => (value ?? string.Empty).Split('\n'))
                     .Select(static line => line.Trim())
                     .Where(static line => !string.IsNullOrWhiteSpace(line)))
        {
            if (TryFormatCaddyJsonLine(line, out var formattedLine, out var isInformational))
            {
                if (isInformational)
                {
                    fallback = string.IsNullOrWhiteSpace(fallback) ? formattedLine : fallback;
                    continue;
                }

                return FormatCaddyProblemForDisplay(formattedLine);
            }

            if (line.StartsWith("Error:", StringComparison.OrdinalIgnoreCase) ||
                line.Contains(" error", StringComparison.OrdinalIgnoreCase) ||
                line.Contains(" failed", StringComparison.OrdinalIgnoreCase) ||
                line.Contains(" invalid", StringComparison.OrdinalIgnoreCase))
            {
                return FormatCaddyProblemForDisplay(line);
            }

            fallback = string.IsNullOrWhiteSpace(fallback) ? line : fallback;
        }

        return string.IsNullOrWhiteSpace(fallback) ? null : FormatCaddyProblemForDisplay(fallback);
    }

    private static string FormatCaddyProblemForDisplay(string problem)
    {
        const string ambiguousSiteMarker = "ambiguous site definition:";
        if (!problem.Contains(ambiguousSiteMarker, StringComparison.OrdinalIgnoreCase))
        {
            return problem;
        }

        var siteDefinition = problem[(problem.IndexOf(ambiguousSiteMarker, StringComparison.OrdinalIgnoreCase) + ambiguousSiteMarker.Length)..].Trim();
        var port = ExtractPortFromSiteDefinition(siteDefinition);
        return string.IsNullOrWhiteSpace(port)
            ? "Two Caddy routes are trying to use the same listener. Use one route with multiple source IPs, or give one route a different source port."
            : $"Two Caddy routes are trying to use source port {port}. Use one route with multiple source IPs, or give one route a different source port.";
    }

    private static string ExtractPortFromSiteDefinition(string siteDefinition)
    {
        var trimmed = siteDefinition.Trim().TrimEnd('.', ';', ',', '"', '\'');
        var colonIndex = trimmed.LastIndexOf(':');
        if (colonIndex < 0 || colonIndex + 1 >= trimmed.Length)
        {
            return string.Empty;
        }

        var portCharacters = trimmed[(colonIndex + 1)..].TakeWhile(char.IsDigit).ToArray();
        return portCharacters.Length == 0 ? string.Empty : new string(portCharacters);
    }

    private static bool TryFormatCaddyJsonLine(string line, out string formattedLine, out bool isInformational)
    {
        formattedLine = line;
        isInformational = false;

        if (!line.StartsWith('{'))
        {
            return false;
        }

        try
        {
            using var document = JsonDocument.Parse(line);
            var root = document.RootElement;
            var level = root.TryGetProperty("level", out var levelProperty)
                ? levelProperty.GetString() ?? string.Empty
                : string.Empty;
            var message = root.TryGetProperty("msg", out var messageProperty)
                ? messageProperty.GetString() ?? string.Empty
                : string.Empty;

            if (string.IsNullOrWhiteSpace(message))
            {
                return true;
            }

            formattedLine = string.IsNullOrWhiteSpace(level)
                ? message
                : $"{level}: {message}";
            isInformational = level.Equals("info", StringComparison.OrdinalIgnoreCase) ||
                              level.Equals("debug", StringComparison.OrdinalIgnoreCase);
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static string SanitizeComment(string value) =>
        value.Replace('\r', ' ').Replace('\n', ' ').Trim();

    private static string BuildPortForwardTargetUrl(CaddyProxyRouteDefinition route)
    {
        var scheme = route.DestinationScheme == CaddyProxyTargetScheme.Https ? "https" : "http";
        return $"{scheme}://{FormatHostForUri(route.DestinationIp)}:{Math.Clamp(route.DestinationPort, 1, 65535)}";
    }

    private static string BuildPortForwardTargetUrl(
        string destinationIp,
        int destinationPort,
        CaddyProxyTargetScheme destinationScheme)
    {
        var scheme = destinationScheme == CaddyProxyTargetScheme.Https ? "https" : "http";
        return $"{scheme}://{FormatHostForUri(destinationIp)}:{Math.Clamp(destinationPort, 1, 65535)}";
    }

    private static OperationLogEntry DowngradeValidationLogsForWorkingPortForward(OperationLogEntry log) =>
        log.Level == OperationLogLevel.Error
            ? log with
            {
                Level = OperationLogLevel.Warning,
                Message = "Caddy validation reported a warning, but this port forward is responding."
            }
            : log;

    private static OperationLogEntry DowngradeSoftConfigurationErrorForWorkingPortForward(OperationLogEntry log)
    {
        if (log.Level != OperationLogLevel.Error)
        {
            return log;
        }

        return log.Message.StartsWith("Main Caddyfile does not import", StringComparison.Ordinal) ||
               log.Message.StartsWith("Managed Caddy include does not contain", StringComparison.Ordinal) ||
               log.Message.Equals("Validate Caddy configuration", StringComparison.Ordinal)
            ? log with { Level = OperationLogLevel.Warning }
            : log;
    }

    private readonly record struct PortForwardRenderKey(
        int SourcePort,
        string DestinationIp,
        int DestinationPort,
        CaddyProxyTargetScheme DestinationScheme);

    private sealed record PortForwardRenderGroup(
        int SourcePort,
        string SourceIp,
        string DestinationIp,
        int DestinationPort,
        CaddyProxyTargetScheme DestinationScheme,
        bool RewriteSecureCookiesForHttp,
        IReadOnlyList<CaddyProxyRouteDefinition> Routes);

    private static string FormatHostForUri(string host)
    {
        var normalized = (host ?? string.Empty).Trim();
        if (System.Net.IPAddress.TryParse(normalized, out var address) &&
            address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6)
        {
            return $"[{normalized.Trim('[', ']')}]";
        }

        return normalized;
    }
}
