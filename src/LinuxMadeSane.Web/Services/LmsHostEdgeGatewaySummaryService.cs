// Copyright (c) 2026 LMS Developer. All rights reserved.
// Applicable licence and release scope: see LICENSE.md for details.

using System.Text.Json;
using LinuxMadeSane.Application.Interfaces;
using LinuxMadeSane.Core.Abstractions;
using LinuxMadeSane.Core.Models;
using LinuxMadeSane.Core.Models.Ai;

namespace LinuxMadeSane.Web.Services;

public sealed record LmsHostEdgeGatewayLink(string Label, string Url);
public sealed record LmsHostEdgeGatewaySummary(int RouteCount, IReadOnlyList<LmsHostEdgeGatewayLink> Links)
{
    public CloudflareDestinationStatus Status { get; init; } = new(null, RouteCount > 0 ? true : null);
    public static LmsHostEdgeGatewaySummary Empty { get; } = new(0, []);
}

public sealed class LmsHostEdgeGatewaySummaryService(
    IServiceScopeFactory scopeFactory,
    ICommandExecutionService commandExecutionService,
    ILogger<LmsHostEdgeGatewaySummaryService> logger)
{
    // Only published route names/paths and presence flags leave the host. A default
    // gateway namespace and tunnel identity are generated even on unconfigured hosts.
    internal static readonly string RemoteProbeCommand = $$"""
        if command -v sudo >/dev/null 2>&1 && sudo -n true 2>/dev/null; then lms_probe_runner='sudo -n python3'; else lms_probe_runner='python3'; fi
        $lms_probe_runner - <<'LMS_EDGE_ROUTES'
        import json, os, re, sqlite3, subprocess, urllib.parse
        candidates = []
        active_env = None
        env_files = ['/etc/linuxmadesane/ce/service.env', '/etc/linuxmadesane/pro/service.env']
        try:
            configured = subprocess.check_output(['systemctl', 'show', 'linux-made-sane.service', '-p', 'EnvironmentFiles', '--value'], stderr=subprocess.DEVNULL, text=True).strip().split()
            if configured and configured[0].startswith('/'):
                active_env = configured[0]
                env_files.insert(0, active_env)
        except Exception:
            pass
        for env_file in env_files:
            try:
                for line in open(env_file):
                    if line.startswith('ConnectionStrings__LinuxMadeSane='):
                        connection = line.split('=', 1)[1].strip().strip('"')
                        for part in connection.split(';'):
                            key, _, value = part.partition('=')
                            if key.strip().lower() in ('data source', 'datasource', 'filename'):
                                candidates.append((value.strip().strip('"'), env_file == active_env))
            except OSError:
                pass
        candidates.extend([('/var/lib/linuxmadesane/ce/linuxmadesane.db', False), ('/var/lib/linuxmadesane/pro/linuxmadesane.db', False)])
        for path, active in dict.fromkeys(candidates):
            if not os.path.isfile(path):
                continue
            try:
                with sqlite3.connect('file:' + urllib.parse.quote(os.path.abspath(path)) + '?mode=ro', uri=True, timeout=2) as db:
                    count = db.execute('SELECT COUNT(*) FROM edge_gateway_routes WHERE Enabled = 1').fetchone()[0]
                    routes = db.execute('SELECT Hostname, TargetPathPrefix FROM edge_gateway_routes WHERE Enabled = 1 ORDER BY Hostname COLLATE NOCASE, TargetPathPrefix LIMIT 5').fetchall()
                    summary = {'routeCount': count, 'routes': [{'hostname': host, 'path': prefix} for host, prefix in routes]}
                    if active:
                        try:
                            local = '{{AiLocalMachine.ManagedHostId:D}}'
                            saved, configured = db.execute('''
                                SELECT EXISTS(SELECT 1 FROM cloudflare_settings WHERE ManagedHostId = ? COLLATE NOCASE
                                               AND length(trim(ApiTokenSecretReference)) > 0),
                                       EXISTS(SELECT 1 FROM edge_gateway_routes)
                                       OR EXISTS(SELECT 1 FROM exposed_service_configs WHERE ManagedHostId = ? COLLATE NOCASE)
                                       OR EXISTS(SELECT 1 FROM cloudflare_settings WHERE ManagedHostId = ? COLLATE NOCASE
                                                 AND (length(trim(AccountId)) > 0 OR length(trim(ZoneId)) > 0))
                            ''', (local, local, local)).fetchone()
                            summary.update(hasToken=bool(saved), hasGateway=bool(configured))
                        except sqlite3.Error:
                            pass  # Older schema. Keep the route summary, leave token status unknown.
                    print(json.dumps(summary))
                    break
            except sqlite3.Error:
                continue
        else:
            # The SSH account may only be able to read the generated Caddy include.
            # Match LMS service matchers exclusively, preserving their configured paths.
            routes = []
            try:
                with open('/etc/caddy/linuxmadesane/edge-gateway.caddy') as config:
                    content = config.read()
                matcher = r'^[ \t]*@edge_route_[0-9a-f]{32} (?:host ([\w.-]+)|\{\n[ \t]+host ([\w.-]+)\n[ \t]+path (/\S*) \3/\*\n[ \t]*\})[ \t]*$'
                for root_host, path_host, prefix in re.findall(matcher, content, re.MULTILINE):
                    routes.append({'hostname': root_host or path_host, 'path': prefix or '/'})
            except OSError:
                pass
            routes.sort(key=lambda r: (r['hostname'].lower(), r['path']))
            print(json.dumps({'routeCount': len(routes), 'routes': routes[:5]}))
        LMS_EDGE_ROUTES
        """;

    // Include synchronous SSH setup in the background read, not the caller's UI circuit.
    public Task<LmsHostEdgeGatewaySummary> GetAsync(ManagedHost host, CancellationToken cancellationToken = default) =>
        Task.Run(() => GetCoreAsync(host, null, cancellationToken), cancellationToken);

    internal Task<LmsHostEdgeGatewaySummary> GetForSharingAsync(ManagedHost host, IHostAdministratorCredentials administrators,
        CancellationToken token) => Task.Run(() => GetCoreAsync(host, administrators, token), token);

    private async Task<LmsHostEdgeGatewaySummary> GetCoreAsync(ManagedHost host, IHostAdministratorCredentials? administrators,
        CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        try
        {
            if (AiLocalMachine.IsLocalMachine(host.Id))
            {
                await using var scope = scopeFactory.CreateAsyncScope();
                var routes = (await scope.ServiceProvider.GetRequiredService<IEdgeGatewayService>().ListRoutesAsync(timeout.Token))
                    .Where(route => route.Enabled).OrderBy(route => route.Hostname, StringComparer.OrdinalIgnoreCase)
                    .ThenBy(route => route.TargetPathPrefix, StringComparer.Ordinal).ToArray();
                return BuildSummary(routes.Length, routes.Take(5).Select(route => (route.Hostname, route.TargetPathPrefix)));
            }

            var result = await commandExecutionService.ExecuteAsync(host, RemoteProbeCommand, cancellationToken: timeout.Token);
            if (!result.IsSuccess) return LmsHostEdgeGatewaySummary.Empty;
            var summary = ParseSummary(result.StandardOutput);
            // The SSH user may only see Caddy. Use the same saved administrator
            // login as token delivery only when the share dialog requests a check.
            if (summary.Status.HasToken is null && administrators is not null &&
                commandExecutionService is ICommandExecutionInputService input &&
                await administrators.ResolveAsync(host.Id, host.Username, timeout.Token) is { } password)
            {
                var retry = await input.ExecuteAsync(host, "sudo -S -p '' -- /bin/sh -c " + LogSearchService.Quote(RemoteProbeCommand),
                    password, cancellationToken: timeout.Token);
                if (retry.IsSuccess) return ParseSummary(retry.StandardOutput);
            }
            return summary;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            logger.LogDebug(exception, "Could not read Edge Gateway routes from LMS host {HostId}.", host.Id);
            return LmsHostEdgeGatewaySummary.Empty;
        }
    }

    internal static LmsHostEdgeGatewaySummary ParseSummary(string json)
    {
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        var summary = BuildSummary(root.GetProperty("routeCount").GetInt32(), root.GetProperty("routes").EnumerateArray()
            .Select(route => (route.GetProperty("hostname").GetString() ?? string.Empty, route.GetProperty("path").GetString() ?? "/")));
        bool? Flag(string key) => root.TryGetProperty(key, out var flag) && flag.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? flag.GetBoolean() : null;
        return summary with { Status = new(Flag("hasToken"), summary.RouteCount > 0 ? true : Flag("hasGateway")) };
    }

    private static LmsHostEdgeGatewaySummary BuildSummary(int count, IEnumerable<(string Hostname, string Path)> routes)
    {
        var links = routes.Where(route => Uri.CheckHostName(route.Hostname) == UriHostNameType.Dns)
            .Select(route =>
            {
                var path = string.IsNullOrWhiteSpace(route.Path) ? "/" : route.Path;
                var uri = new UriBuilder(Uri.UriSchemeHttps, route.Hostname) { Path = path }.Uri;
                return new LmsHostEdgeGatewayLink(route.Hostname + (path == "/" ? "" : path), uri.AbsoluteUri);
            }).DistinctBy(link => link.Url, StringComparer.OrdinalIgnoreCase).Take(5).ToArray();
        return new LmsHostEdgeGatewaySummary(Math.Max(count, links.Length), links);
    }
}
