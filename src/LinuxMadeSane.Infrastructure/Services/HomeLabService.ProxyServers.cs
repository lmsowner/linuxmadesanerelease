// Copyright (c) 2026 LMS Developer. All rights reserved.
// Applicable licence and release scope: see LICENSE.md for details.

using System.Net;
using System.Security.Cryptography.X509Certificates;
using LinuxMadeSane.Core.Models.Ai;
using System.Net.NetworkInformation;
using System.Globalization;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using LinuxMadeSane.Application.Contracts.HomeLab;
using LinuxMadeSane.Core.Enums;
using LinuxMadeSane.Core.Models.HomeLab;
using LinuxMadeSane.Core.Models.RdpOptimizer;
using LinuxMadeSane.Infrastructure.Persistence.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace LinuxMadeSane.Infrastructure.Services;

public sealed partial class HomeLabService
{
    private static readonly SemaphoreSlim ProxyConfigurationLock = new(1, 1);
    private static HomeLabAppManifest InstalledManifest(HomeLabInstallationEntity installation)
    {
        var app = HomeLabCatalog.GetApp(installation.AppId);
        return app.Id == HomeLabProxySettings.AppId
            ? app with { Ports = HomeLabProxySettings.Read(DeserializeDictionary(installation.ConfigurationJson)).Listeners().ToArray() }
            : app;
    }

    public async Task<HomeLabOperationResult> SaveProxyAsync(Guid? id, HomeLabInstallRequest request, CancellationToken ct = default, Guid? repairGatewayId = null)
    {
        await ProxyConfigurationLock.WaitAsync(ct);
        try
        {
            if (request.AppId != HomeLabProxySettings.AppId || string.IsNullOrWhiteSpace(request.DisplayName) || request.DisplayName.Length > 100)
                throw new InvalidOperationException("Enter a proxy name of up to 100 characters.");
            if (id is null)
            {
                var proposed = HomeLabProxySettings.Read(request.Configuration ?? new Dictionary<string,string>());
                _ = HomeLabProxyPolicy.Configuration(proposed,request.SecretConfiguration?.GetValueOrDefault("password"));
                var selectedGateway = IsVpnRouteSelected(request.Configuration)
                    ? await ResolveVpnGatewayAsync(ResolveVpnGatewayId(request.Configuration),ct) : null;
                // A gateway recreation persists health before installation has finished.
                // Keep the pending proxy, secret references and reservations in one transaction.
                await using var transaction = await dbContext.Database.BeginTransactionAsync(ct);
                var result = await InstallDeploymentAsync(request.AppId,request.DisplayName,null,request.Configuration,
                    request.SecretConfiguration,request.EdgeGateway,null,null,ct);
                if (result.Succeeded) await transaction.CommitAsync(ct);
                else
                {
                    await transaction.RollbackAsync(CancellationToken.None);
                    await transaction.DisposeAsync();
                    dbContext.ChangeTracker.Clear();
                    if (selectedGateway != null)
                    {
                        var settingsToRemove = HomeLabProxySettings.Read(request.Configuration!);
                        var current = await InspectContainerAsync(selectedGateway.ContainerName,CancellationToken.None);
                        if (current == null || settingsToRemove.Listeners().Any(p => current?["HostConfig"]?["PortBindings"]?[$"{p.ContainerPort}/tcp"] != null))
                        {
                            var tracked = await dbContext.HomeLabInstallations.SingleAsync(i => i.Id == selectedGateway.Id,CancellationToken.None);
                            await RebuildProxyGatewayAsync(tracked,Guid.Empty,CancellationToken.None);
                        }
                    }
                }
                return result;
            }
            var settings = HomeLabProxySettings.Read(request.Configuration!);
            settings.ValidateHostBindings();
            var entity = await dbContext.HomeLabInstallations.Include(i => i.Deployment)
                .SingleAsync(i => i.Id == id && i.AppId == HomeLabProxySettings.AppId,ct);
            EnsureLmsOwns(entity);
            var oldSettings = HomeLabProxySettings.Read(DeserializeDictionary(entity.ConfigurationJson));
            var oldConfig = entity.ConfigurationJson;
            var oldSecrets = entity.SecretConfigurationJson;
            var oldPorts = entity.PortMappingsJson;
            bool replacementStarted = false;
            var oldMode = entity.NetworkMode;
            var oldName = entity.DisplayName;
            if (settings.Listeners().Any(p => HomeLabContainerPortPlan.GatewayPublishedPorts().Any(r => r.Port == p.ContainerPort) ||
                (!oldSettings.Listeners().Any(l => l.ContainerPort == p.ContainerPort) && !IsTcpPortAvailable(p.ContainerPort))))
                throw new InvalidOperationException("A listener port is already in use. Select another port.");
            var references = DeserializeDictionary(oldSecrets);
            var oldReference = references.GetValueOrDefault("password");
            var password = request.SecretConfiguration?.GetValueOrDefault("password");
            var retainSecret = string.IsNullOrEmpty(password) && oldReference != null && settings.Username.Length > 0;
            if (retainSecret) password = await secretStore.ResolveSecretAsync(oldReference!,ct);
            _ = HomeLabProxyPolicy.Configuration(settings,password);
            var gateway = IsVpnRouteSelected(request.Configuration) ? await ResolveVpnGatewayAsync(ResolveVpnGatewayId(request.Configuration),ct)
                ?? throw new InvalidOperationException("Select an installed VPN gateway.") : null;
            if (gateway != null) await EnsureVpnNamespacePortAvailabilityAsync(InstalledManifest(entity) with { Ports = settings.Listeners().ToArray() },gateway.ContainerName,id,ct);
            var newMode = gateway == null ? "bridge" : "container:" + gateway.ContainerName;
            var oldGateway = oldMode.StartsWith("container:") ? await dbContext.HomeLabInstallations.SingleOrDefaultAsync(i => i.ContainerName == oldMode.Substring(10),ct) : null;
            var rebuildGateway = gateway != null && (oldMode != newMode || !oldSettings.HasSameGatewayBindings(settings));
            if (gateway != null && !rebuildGateway)
            {
                EnsureLmsOwns(gateway);
                var live = await InspectContainerAsync(gateway.ContainerName,ct);
                if (live == null || live["Config"]?["Labels"]?["com.linuxmadesane.homelab.deployment"]?.ToString() != gateway.DeploymentId.ToString())
                    throw new InvalidOperationException("Cannot verify the VPN gateway. Check its status and try again.");
                if (!HasProxyBindings(live,settings))
                {
                    if (repairGatewayId != gateway.Id) throw new ProxyGatewayRepairRequiredException(gateway.Id);
                    rebuildGateway = true;
                }
            }

            var previous = await InspectContainerAsync(entity.ContainerName,ct);
            if (previous != null && previous["Config"]?["Labels"]?["com.linuxmadesane.homelab.deployment"]?.ToString() != entity.DeploymentId.ToString())
                throw new InvalidOperationException("The container belongs to another deployment.");
            if (previous != null && !rebuildGateway && oldMode == newMode && oldSettings.HasSameConfiguration(settings) &&
                (retainSecret || settings.Username.Length == 0))
            {
                if (oldName != request.DisplayName.Trim() || oldSettings.MatchClientNetworks != settings.MatchClientNetworks)
                {
                    // The editor preference does not affect running proxy or gateway policy.
                    var metadata = DeserializeDictionary(oldConfig);
                    metadata[HomeLabProxySettings.ConfigurationKey] = JsonSerializer.Serialize(settings);
                    entity.ConfigurationJson = JsonSerializer.Serialize(metadata);
                    entity.DisplayName = entity.Deployment!.Name = request.DisplayName.Trim();
                    entity.UpdatedAtUtc = DateTimeOffset.UtcNow;
                    await dbContext.SaveChangesAsync(ct);
                }
                return Success("Proxy saved.",entity.DisplayName,[],ToHealth(entity.HealthState));
            }

            var newReference = settings.Username.Length == 0 ? null : retainSecret ? oldReference :
                await secretStore.StoreSecretAsync(password!,"Home Lab proxy password",ct);
            var changedGateways = new Stack<HomeLabInstallationEntity>();
            async Task ApplyGatewayAsync(HomeLabInstallationEntity target)
            {
                changedGateways.Push(target);
                await RebuildProxyGatewayAsync(target,entity.Id,ct);
            }
            try
            {
                if (previous != null)
                {
                    EnsureSuccess(await RunDockerAsync(["rm","-f",previous["Id"]!.ToString()],"Replace selected proxy listener",ct),"Could not stop the previous listener.");
                }
                var config = DeserializeDictionary(oldConfig);
                config[HomeLabProxySettings.ConfigurationKey] = JsonSerializer.Serialize(settings);
                config.Remove("vpn-gateway");
                config["network-route"] = gateway == null ? "Direct (no VPN)" : "VPN Gateway (Gluetun)";
                if (gateway != null) config["vpn-gateway"] = gateway.Id.ToString();
                entity.ConfigurationJson = JsonSerializer.Serialize(config);
                entity.SecretConfigurationJson = JsonSerializer.Serialize(newReference == null ? new Dictionary<string,string>() : new() { ["password"] = newReference });
                entity.NetworkMode = newMode;
                entity.DisplayName = entity.Deployment!.Name = request.DisplayName.Trim();
                if (oldGateway != null && oldGateway.Id != gateway?.Id) await ApplyGatewayAsync(oldGateway);
                if (gateway != null && rebuildGateway) await ApplyGatewayAsync(gateway);
                var run = await RunProxyAsync(entity,ct);
                if (!run.Succeeded) throw new InvalidOperationException(run.Result!.Detail);
                replacementStarted = true;
                entity.PortMappingsJson = JsonSerializer.Serialize(run.PortBindings,JsonOptions);
                entity.UpdatedAtUtc = DateTimeOffset.UtcNow;
                await RefreshHealthInternalAsync(entity,ct);
                await dbContext.SaveChangesAsync(ct);
            }
            catch
            {
                if (replacementStarted)
                {
                    var replacement = await InspectContainerAsync(entity.ContainerName,CancellationToken.None);
                    if (replacement?["Config"]?["Labels"]?["com.linuxmadesane.homelab.deployment"]?.ToString() == entity.DeploymentId.ToString())
                        EnsureSuccess(await RunDockerAsync(["rm","-f",replacement["Id"]!.ToString()],"Roll back replacement proxy",CancellationToken.None),"Could not stop replacement listener.");
                }
                entity.PortMappingsJson = oldPorts;
                entity.ConfigurationJson = oldConfig;
                entity.SecretConfigurationJson = oldSecrets;
                entity.NetworkMode = oldMode;
                entity.DisplayName = entity.Deployment!.Name = oldName;
                await dbContext.SaveChangesAsync(CancellationToken.None);
                if (newReference != null && newReference != oldReference) await secretStore.DeleteSecretAsync(newReference,CancellationToken.None);
                foreach (var changed in changedGateways)
                    await RebuildProxyGatewayAsync(changed,entity.Id,CancellationToken.None);
                if (await InspectContainerAsync(entity.ContainerName,CancellationToken.None) == null)
                {
                    var restored = await RunProxyAsync(entity,CancellationToken.None);
                    if (!restored.Succeeded) throw new InvalidOperationException("Original settings restored. The listener is stopped: " + restored.Result!.Detail);
                }
                throw;
            }
            if (oldReference != null && newReference != oldReference) await secretStore.DeleteSecretAsync(oldReference,ct);
            return Success("Proxy saved.",entity.DisplayName,[],ToHealth(entity.HealthState));
        }
        finally { ProxyConfigurationLock.Release(); }
    }

    private async Task RebuildProxyGatewayAsync(HomeLabInstallationEntity gateway, Guid pendingProxy, CancellationToken ct)
    {
        var result = await RecreateVpnGatewayAsync(gateway,[],false,ct,pendingProxy);
        if (!result.Succeeded) throw new InvalidOperationException(result.Detail);
    }

    public async Task<IReadOnlyList<HomeLabAppInstallation>> GetProxyInstallationsAsync(CancellationToken ct = default)
    {
        var entries = await dbContext.HomeLabInstallations.AsNoTracking()
            .Where(i => i.AppId == HomeLabProxySettings.AppId || i.AppId == "vpn-gateway" || i.NetworkMode.StartsWith("container:")).OrderBy(i => i.DisplayName).ToListAsync(ct);
        return entries.Select(MapInstallation).ToArray();
    }

    public async Task<HomeLabProxySettings> GetProxySettingsAsync(Guid id, CancellationToken ct = default)
    {
        var entity = await dbContext.HomeLabInstallations.AsNoTracking()
            .SingleAsync(i => i.Id == id && i.AppId == HomeLabProxySettings.AppId, ct);
        return HomeLabProxySettings.Read(DeserializeDictionary(entity.ConfigurationJson));
    }

    private async Task<List<HomeLabPortManifest>> GatewayProxyListenersAsync(string gateway, CancellationToken ct)
    {
        var mode = "container:" + gateway;
        await dbContext.HomeLabInstallations.Where(i => i.AppId == HomeLabProxySettings.AppId && i.NetworkMode == mode).LoadAsync(ct);
        return dbContext.HomeLabInstallations.Local.Where(i => i.AppId == HomeLabProxySettings.AppId && i.NetworkMode == mode)
            .SelectMany(i => HomeLabProxySettings.Read(DeserializeDictionary(i.ConfigurationJson)).PublishedListeners()).ToList();
    }

    private async Task<ContainerRunResult> RunProxyAsync(HomeLabInstallationEntity installation, CancellationToken ct)
    {
        var settings = HomeLabProxySettings.Read(DeserializeDictionary(installation.ConfigurationJson));
        var listeners = settings.PublishedListeners().ToArray();
        var bindings = listeners.Select(p => new HomeLabPortBinding(p.Name,p.ContainerPort,p.ContainerPort,p.HostBindingAddress)).ToArray();
        var viaVpn = installation.NetworkMode.StartsWith("container:", StringComparison.Ordinal);
        var uid = HomeLabProxyPolicy.UserId(settings);
        var args = new List<string> { "run", "--detach", "--name", installation.ContainerName,
            "--network", viaVpn ? installation.NetworkMode : installation.NetworkName,
            "--restart", ResolveRestartPolicy(installation), "--read-only", "--cap-drop", "ALL",
            "--security-opt", "no-new-privileges", "--user", $"{uid}:{uid}", "--memory", "128m", "--pids-limit", "96",
            "--ulimit", "nofile=1024:1024", "--log-opt", "max-size=1m", "--log-opt", "max-file=2",
            "--tmpfs", $"/run/proxy:rw,noexec,nosuid,nodev,size=1m,mode=0700,uid={uid},gid={uid}",
            "--label", "com.linuxmadesane.homelab=true", "--label", $"com.linuxmadesane.homelab.app={installation.AppId}",
            "--label", $"com.linuxmadesane.homelab.deployment={installation.DeploymentId}",
            "--health-cmd", "test \"$(cat /proc/1/comm)\" = gost", "--health-interval", "15s", "--health-retries", "2" };
        if (!viaVpn)
            foreach (var p in listeners)
                args.AddRange(["--publish", HomeLabContainerPortPlan.Publish(p.HostBindingAddress,p.ContainerPort.ToString(),p.ContainerPort,"tcp")]);
        // A new container or namespace has an empty tmpfs, including on daemon restart.
        args.AddRange(["--entrypoint", "/bin/sh", HomeLabProxySettings.Image, "-ec",
            "until test -s /run/proxy/config.json; do sleep 1; done; exec /bin/gost -C /run/proxy/config.json"]);
        var run = await RunDockerAsync(args, "Create private proxy listener", ct);
        if (run.ExitCode != 0) return ContainerRunResult.Failed(Failure("Proxy creation failed.", NormalizeFailure(run), [], HomeLabHealthState.Failed));
        var id = run.StandardOutput.Trim();
        try
        {
            // The gateway may still be connecting after its ports were published.
            // The process stays behind the empty-tmpfs gate until the watchdog sees a healthy VPN.
            if (DeserializeDictionary(installation.ConfigurationJson).GetValueOrDefault("lms-proxy-stopped") == "true")
            {
                EnsureSuccess(await RunDockerAsync(["stop",id],"Retain stopped proxy state",ct),"Could not retain proxy state.");
                return ContainerRunResult.Completed(bindings);
            }
            var gateway = viaVpn ? await InspectContainerAsync(installation.NetworkMode[10..],ct) : null;
            if (!viaVpn || gateway?["State"]?["Health"]?["Status"]?.ToString() == "healthy")
                await ActivateProxyAsync(installation, id, settings, ct);
            return ContainerRunResult.Completed(bindings);
        }
        catch
        {
            await RunDockerAsync(["rm","-f",id], "Remove incomplete proxy listener", CancellationToken.None);
            throw;
        }
    }

    private async Task ActivateProxyAsync(HomeLabInstallationEntity installation, string id, HomeLabProxySettings settings, CancellationToken ct)
    {
        if (settings.Address == HomeLabProxySettings.AllIPv4) settings.ValidateHostBindings();
        var viaVpn = installation.NetworkMode.StartsWith("container:", StringComparison.Ordinal);
        var container = await InspectContainerAsync(id, ct);
        if (container?["Config"]?["Labels"]?["com.linuxmadesane.homelab.deployment"]?.ToString() != installation.DeploymentId.ToString() ||
            container["Config"]?["Image"]?.ToString() != HomeLabProxySettings.Image)
            throw new InvalidOperationException("The proxy container identity has changed. Recreate this instance.");
        var networkOwner = container;
        if (viaVpn)
        {
            networkOwner = await InspectContainerAsync(installation.NetworkMode[10..], ct);
            if (networkOwner?["State"]?["Health"]?["Status"]?.ToString() != "healthy" || !HasProxyBindings(networkOwner,settings) ||
                container["HostConfig"]?["NetworkMode"]?.ToString() != "container:" + networkOwner["Id"]?.ToString())
                throw new InvalidOperationException("Waiting for the selected VPN gateway and its protected network namespace.");
        }
        await ApplyProxyPolicyAsync(installation,id,settings,networkOwner,viaVpn,false,ct);
        var secrets = DeserializeDictionary(installation.SecretConfigurationJson);
        var password = secrets.TryGetValue("password", out var reference) ? await secretStore.ResolveSecretAsync(reference,ct) : null;
        if (settings.CertificateHost.Length > 0)
        {
            if (settings.RequestCertificate) await EnsureProxyCertificateAsync(settings.CertificateHost,ct);
            await LoadProxyCertificateAsync(id,settings,ct);
        }
        await DockerInputAsync(["exec","-i",id,"sh","-ec",
            "umask 077; cat > /run/proxy/pending && mv /run/proxy/pending /run/proxy/config.json"],
            HomeLabProxyPolicy.Configuration(settings,password), "Activate proxy configuration",ct);
        for (var attempt = 0; attempt < 10; attempt++)
        {
            var check = await RunDockerAsync(["exec",id,"sh","-c","test \"$(cat /proc/1/comm)\" = gost"],"Verify proxy startup",ct);
            if (check.ExitCode == 0) return;
            await Task.Delay(250, ct);
        }
        throw new InvalidOperationException("The proxy did not start with the selected listeners and certificate.");
    }

    private async Task ApplyProxyPolicyAsync(HomeLabInstallationEntity installation,string id,HomeLabProxySettings settings,
        JsonObject networkOwner,bool viaVpn,bool onlyIfChanged,CancellationToken ct)
    {
        var networks = networkOwner["NetworkSettings"]?["Networks"]?.AsObject();
        if (networks is null || networks.Count != 1)
            throw new InvalidOperationException("Proxy access requires one identifiable Docker network.");
        var addresses = new[] { "Gateway", "IPv6Gateway" }.Select(key => networks.First().Value?[key]?.ToString())
            .Where(s => IPAddress.TryParse(s, out _)).Select(s => IPAddress.Parse(s!)).ToArray();
        if (addresses.Length == 0) throw new InvalidOperationException("Docker did not report the network gateway. Listener remains closed.");
        var local = NetworkInterface.GetAllNetworkInterfaces().SelectMany(n => n.GetIPProperties().UnicastAddresses).Select(a => a.Address);
        var peers = viaVpn ? await GetWireGuardPeersAsync(networkOwner["Id"]!.ToString(),ct) : [];
        var rules = HomeLabProxyPolicy.Firewall(installation.Id, settings, viaVpn, local, addresses,peers);
        var digest = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(rules)));
        if (onlyIfChanged)
        {
            var previous = await RunDockerAsync(["exec",id,"cat","/run/proxy/policy.sha256"],"Check active proxy network policy",ct);
            if (previous.ExitCode == 0 && previous.StandardOutput.Trim() == digest) return;
        }
        await DockerInputAsync(["run","--rm","-i","--read-only","--cap-drop","ALL","--cap-add","NET_ADMIN",
            "--network","container:"+id,"--entrypoint","nft",HomeLabProxySettings.Image,"-f","-"], rules, "Apply proxy network policy", ct);
        await DockerInputAsync(["exec","-i",id,"sh","-ec","cat > /run/proxy/policy.sha256"],digest,"Record applied network policy",ct);
    }

    private async Task<IReadOnlyList<ProxyWireGuardPeer>> GetWireGuardPeersAsync(string gatewayId,CancellationToken ct)
    {
        var links = await RunDockerAsync(["exec",gatewayId,"ip","-j","-d","link","show"],"Identify VPN tunnel interfaces",ct);
        EnsureSuccess(links,"Cannot identify the gateway tunnel.");
        var devices = JsonNode.Parse(links.StandardOutput)!.AsArray()
            .Where(l => l?["linkinfo"]?["info_kind"]?.ToString() == "wireguard").Select(l => l!["ifname"]!.ToString()).ToHashSet();
        if (devices.Count == 0) return [];
        var rules = await RunDockerAsync(["exec",gatewayId,"ip","-j","rule","show"],"Identify WireGuard transport mark",ct);
        EnsureSuccess(rules,"Cannot identify the VPN routing policy.");
        var peers = new List<ProxyWireGuardPeer>();
        foreach (var rule in JsonNode.Parse(rules.StandardOutput)!.AsArray().OfType<JsonObject>())
        {
            var markText = rule["fwmark"]?.ToString();
            if (!rule.ContainsKey("not") || markText?.StartsWith("0x") != true ||
                !uint.TryParse(markText.AsSpan(2),NumberStyles.HexNumber,CultureInfo.InvariantCulture,out var mark) || mark == 0 ||
                !uint.TryParse(rule["table"]?.ToString(),out var table)) continue;
            var routes = await RunDockerAsync(["exec",gatewayId,"ip","-j","route","show","table",table.ToString()],"Verify WireGuard default route",ct);
            if (routes.ExitCode != 0 || !JsonNode.Parse(routes.StandardOutput)!.AsArray().Any(r => r?["dst"]?.ToString() == "default" &&
                devices.Contains(r["dev"]?.ToString() ?? ""))) continue;
            foreach (var executable in new[] { "iptables","ip6tables" })
            {
                var allowed = await RunDockerAsync(["exec",gatewayId,executable,"-S","OUTPUT"],"Identify admitted VPN transport peers",ct);
                if (allowed.ExitCode != 0) continue;
                foreach (var line in allowed.StandardOutput.Split('\n'))
                {
                    var words = line.Split(' ',StringSplitOptions.RemoveEmptyEntries);
                    string? Value(string option) { var n = Array.IndexOf(words,option); return n >= 0 && n+1 < words.Length ? words[n+1] : null; }
                    if (Value("-j") != "ACCEPT" || Value("-p") != "udp" || !int.TryParse(Value("--dport"),out var port) || port is < 1 or > 65535 ||
                        !System.Net.IPNetwork.TryParse(Value("-d"),out var net) ||
                        net.PrefixLength != (net.BaseAddress.AddressFamily == AddressFamily.InterNetwork ? 32 : 128)) continue;
                    peers.Add(new(mark,net.BaseAddress,port));
                }
            }
        }
        return peers.Distinct().OrderBy(p => p.Mark).ThenBy(p => p.Address.ToString(),StringComparer.Ordinal).ThenBy(p => p.Port).ToArray();
    }

    private async Task DockerInputAsync(string[] args, string payload, string description,CancellationToken ct)
    {
        var result = await RunAsync(new LinuxCommandRequest("docker",args,true,TimeSpan.FromSeconds(45),description)
            { StandardInputBytes = Encoding.UTF8.GetBytes(payload) },ct);
        if (result.ExitCode != 0) throw new InvalidOperationException($"{description} failed. Check Docker and kernel nftables support.");
    }

    public async Task<IReadOnlyList<string>> GetProxyCertificateHostsAsync(CancellationToken ct = default)
    {
        const string discover = """
            for cert in /etc/letsencrypt/live/*/fullchain.pem; do
                [ -r "$cert" ] || continue
                host=${cert%/fullchain.pem}
                host=${host##*/}
                printf '%s\n' "${host#lms-proxy-}"
            done
            for cert in /var/lib/caddy/.local/share/caddy/certificates/*/*/*.crt; do
                [ -r "$cert" ] || continue
                host=${cert##*/}
                printf '%s\n' "${host%.crt}"
            done
            """;
        var result = await RunAsync(new LinuxCommandRequest("sh",["-c",discover],true,TimeSpan.FromSeconds(5),"List proxy certificate hostnames"),ct);
        if (result.ExitCode != 0) return [];
        return result.StandardOutput.Split('\n',StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .Where(host => Uri.CheckHostName(host) == UriHostNameType.Dns).Distinct(StringComparer.OrdinalIgnoreCase)
            .Order(StringComparer.OrdinalIgnoreCase).Take(256).ToArray();
    }

    private async Task EnsureProxyCertificateAsync(string host, CancellationToken ct)
    {
        var fresh = await RunAsync(new LinuxCommandRequest("openssl",
            ["x509","-checkend","2592000","-noout","-in",$"/etc/letsencrypt/live/lms-proxy-{host}/cert.pem"],true,
            TimeSpan.FromSeconds(5),"Check managed proxy certificate lifetime"),ct);
        const string credentialsPath = "/run/linux-made-sane/proxy-acme/cloudflare.ini";
        if (fresh.ExitCode == 0)
        {
            var present = await RunAsync(new LinuxCommandRequest("test",["-s",credentialsPath],true,TimeSpan.FromSeconds(5),"Check renewal credentials"),ct);
            if (present.ExitCode == 0) return;
        }
        var profile = proxyDns == null ? null : await proxyDns.GetSettingsAsync(AiLocalMachine.ManagedHostId,ct);
        if (profile?.ApiTokenSecretReference == null)
            throw new InvalidOperationException("Configure Cloudflare DNS in Edge Gateway before requesting a certificate.");
        if (fresh.ExitCode != 0)
        {
            var cloudflare = await edgeGatewayService.GetCloudflareStatusAsync(ct);
            if (!cloudflare.Domains.Any(zone => !zone.Paused && (host.Equals(zone.DomainName,StringComparison.OrdinalIgnoreCase) ||
                host.EndsWith("." + zone.DomainName,StringComparison.OrdinalIgnoreCase))))
                throw new InvalidOperationException("Choose a hostname in one of this host's Edge Gateway DNS zones.");
        }
        var token = await secretStore.ResolveSecretAsync(profile.ApiTokenSecretReference,ct);
        if (string.IsNullOrWhiteSpace(token) || token.Any(char.IsWhiteSpace))
            throw new InvalidOperationException("The saved Edge Gateway DNS token is unavailable.");
        // Certbot owns issuance. Its DNS plugin reads a root-only credential in tmpfs.
        // An existing registered ACME account is required; no terms are accepted on behalf of the owner.
        const string issue = """
            set -eu
            umask 077
            dir=/run/linux-made-sane/proxy-acme
            install -d -m 0700 "$dir"
            file=$(mktemp "$dir/credentials.XXXXXX")
            trap 'rm -f "$file"' EXIT
            cat > "$file"
            mv -f "$file" "$dir/cloudflare.ini"
            [ "$2" = issue ] || exit 0
            marker="$dir/attempt-$1"
            if [ -f "$marker" ] && [ -n "$(find "$marker" -mmin -60 -print)" ]; then exit 75; fi
            touch "$marker"
            certbot show_account --non-interactive >/dev/null
            certbot certonly --non-interactive --keep-until-expiring --dns-cloudflare --dns-cloudflare-credentials "$dir/cloudflare.ini" --cert-name "lms-proxy-$1" -d "$1" >/dev/null
            rm -f "$marker"
            """;
        var result = await RunAsync(new LinuxCommandRequest("sh",["-c",issue,"proxy-dns",host,fresh.ExitCode == 0 ? "restore" : "issue"],true,TimeSpan.FromMinutes(3),
            "Request proxy certificate through Edge Gateway DNS") { StandardInputBytes = Encoding.UTF8.GetBytes($"dns_cloudflare_api_token = {token}\n") },ct);
        if (result.ExitCode == 75) throw new InvalidOperationException("Certificate renewal will be retried within one hour. Check Certbot and DNS permissions.");
        if (result.ExitCode != 0)
            throw new InvalidOperationException("Certificate issuance failed. Check Certbot, its registered ACME account, the Cloudflare DNS plugin and DNS edit permission.");
    }

    private const string FindProxyCertificate = """
        set -eu
        host=$1
        id=$2
        base=/etc/letsencrypt/live/$3
        if [ ! -r "$base/fullchain.pem" ] && [ "$3" = "$host" ] && [ -r "/etc/letsencrypt/live/lms-proxy-$host/fullchain.pem" ]; then
            base=/etc/letsencrypt/live/lms-proxy-$host
        fi
        cert="$base/fullchain.pem"
        key="$base/privkey.pem"
        chain="$base/chain.pem"
        leaf="$base/cert.pem"
        if [ ! -r "$cert" ] && [ "$3" = "$host" ]; then
            for candidate in /var/lib/caddy/.local/share/caddy/certificates/*/"$host"/"$host.crt"; do
                [ -r "$candidate" ] || continue
                cert=$candidate
                key=${candidate%.crt}.key
                chain=$cert
                leaf=$cert
                break
            done
        fi
        """;

    private async Task<bool> LoadProxyCertificateAsync(string container, HomeLabProxySettings settings,CancellationToken ct,bool checkOnly = false)
    {
        const string install = """
            openssl verify -purpose sslserver -verify_hostname "$host" -untrusted "$chain" "$leaf" >/dev/null
            docker exec -i "$id" sh -ec 'umask 077; cat > /run/proxy/cert.pem' < "$cert"
            docker exec -i "$id" sh -ec 'umask 077; cat > /run/proxy/key.pem' < "$key"
            """;
        const string compare = """
            test -r "$cert"
            installed=$(docker exec "$id" sha256sum /run/proxy/cert.pem)
            current=$(sha256sum "$cert")
            [ "${installed%% *}" = "${current%% *}" ] && exit 0
            openssl verify -purpose sslserver -verify_hostname "$host" -untrusted "$chain" "$leaf" >/dev/null
            exit 3
            """;
        var host = settings.CertificateHost;
        var script = FindProxyCertificate + "\n" + (checkOnly ? compare : install);
        var result = await RunAsync(new LinuxCommandRequest("sh",["-c",script,"proxy-certificate",host,container,
            settings.RequestCertificate ? "lms-proxy-" + host : host],true,TimeSpan.FromSeconds(15),"Check trusted proxy certificate"),ct);
        if (checkOnly && result.ExitCode == 3) return true;
        if (result.ExitCode != 0) throw new InvalidOperationException("A valid trusted certificate and private key are required for the selected hostname.");
        return false;
    }

    public async Task RestoreProxyListenersAsync(CancellationToken ct)
    {
        if (!await ProxyConfigurationLock.WaitAsync(0,ct)) return;
        try
        {
            var installations = await dbContext.HomeLabInstallations.Where(i => i.AppId == HomeLabProxySettings.AppId).ToListAsync(ct);
            foreach (var installation in installations.Where(i => !IsExternallyManaged(i)))
            {
                try { await ReconcileProxyAsync(installation,ct); }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    if (installation.HealthDetail != ex.Message)
                        logger.LogWarning("Proxy {Id}: {Reason}", installation.Id, ex.Message);
                    installation.HealthState = (int)HomeLabHealthState.Blocked;
                    installation.HealthDetail = ex.Message;
                }
                installation.UpdatedAtUtc = DateTimeOffset.UtcNow;
            }
            if (installations.Count > 0) await dbContext.SaveChangesAsync(ct);
        }
        finally { ProxyConfigurationLock.Release(); }
    }

    private async Task ReconcileProxyAsync(HomeLabInstallationEntity installation,CancellationToken ct)
    {
        var container = await InspectContainerAsync(installation.ContainerName,ct);
        var config = DeserializeDictionary(installation.ConfigurationJson);
        if (config.GetValueOrDefault("lms-proxy-stopped") == "true")
        {
            installation.HealthState = (int)HomeLabHealthState.Stopped;
            installation.HealthDetail = "Stopped.";
            return;
        }
        var settings = HomeLabProxySettings.Read(config);
        var running = container?["State"]?["Running"]?.GetValue<bool>() == true;
        var id = container?["Id"]?.ToString();
        JsonObject? networkOwner = container;
        if (container != null && (container["Config"]?["Labels"]?["com.linuxmadesane.homelab.deployment"]?.ToString() != installation.DeploymentId.ToString() ||
            container["Config"]?["Image"]?.ToString() != HomeLabProxySettings.Image))
            throw new InvalidOperationException("Container ownership changed. Review the proxy before restarting it.");
        // Wildcard sockets also cover interfaces added after the proxy was saved.
        if (running && id != null && settings.Address == HomeLabProxySettings.AllIPv4 && !settings.PublicAccess)
        {
            try { settings.ValidateHostBindings(); }
            catch (InvalidOperationException)
            {
                EnsureSuccess(await RunDockerAsync(["stop",id],"Pause wildcard proxy after interface change",ct),
                    "Could not stop the wildcard proxy after an interface change.");
                throw;
            }
        }
        if (installation.NetworkMode.StartsWith("container:"))
        {
            var gateway = await InspectContainerAsync(installation.NetworkMode[10..],ct);
            networkOwner = gateway;
            var healthy = gateway?["State"]?["Health"]?["Status"]?.ToString() == "healthy";
            var attached = gateway != null && container?["HostConfig"]?["NetworkMode"]?.ToString() == "container:" + gateway["Id"]?.ToString() &&
                DateTimeOffset.TryParse(container["State"]?["StartedAt"]?.ToString(),out var proxyStarted) &&
                DateTimeOffset.TryParse(gateway["State"]?["StartedAt"]?.ToString(),out var gatewayStarted) && proxyStarted >= gatewayStarted;
            if (!healthy)
            {
                if (running && id != null)
                    EnsureSuccess(await RunDockerAsync(["stop",id],"Pause proxy while VPN is unavailable",ct),"Could not stop proxy.");
                throw new InvalidOperationException("Waiting for the selected VPN gateway. Proxy access is blocked.");
            }
            if (!attached || !running)
            {
                if (!HasProxyBindings(gateway!,settings)) throw new InvalidOperationException("VPN listener mappings are missing. Save the proxy to restore them.");
                if (id != null) EnsureSuccess(await RunDockerAsync(["rm","-f",id],"Release previous VPN namespace",ct),"Could not release previous proxy.");
                var recreated = await RunProxyAsync(installation,ct);
                if (!recreated.Succeeded) throw new InvalidOperationException(recreated.Result!.Detail);
                return;
            }
        }
        if (!running || id == null)
        {
            installation.HealthState = (int)HomeLabHealthState.Stopped;
            installation.HealthDetail = "Listener is stopped.";
            return;
        }
        var waiting = await RunDockerAsync(["exec",id,"test","!","-f","/run/proxy/config.json"],"Check proxy startup state",ct);
        if (waiting.ExitCode == 0)
            await ActivateProxyAsync(installation,id,settings,ct);
        else if (networkOwner != null)
            await ApplyProxyPolicyAsync(installation,id,settings,networkOwner,installation.NetworkMode.StartsWith("container:"),true,ct);
        if (waiting.ExitCode != 0 && settings.CertificateHost.Length > 0)
        {
            if (settings.RequestCertificate) await EnsureProxyCertificateAsync(settings.CertificateHost,ct);
            if (await LoadProxyCertificateAsync(id,settings,ct,checkOnly:true))
            {
                EnsureSuccess(await RunDockerAsync(["restart",id],"Reload renewed proxy certificate",ct),"Proxy restart failed.");
                await ActivateProxyAsync(installation,id,settings,ct);
            }
        }
        var health = ResolveHealth(container!);
        installation.HealthState = (int)health.Item1;
        installation.HealthDetail = health.Item2;
    }

    internal static bool HasProxyBindings(JsonObject gateway, HomeLabProxySettings settings)
    {
        const string key = "FIREWALL_INPUT_PORTS=";
        var inputs = gateway["Config"]?["Env"]?.AsArray().Select(entry => entry?.ToString())
            .LastOrDefault(entry => entry?.StartsWith(key, StringComparison.Ordinal) == true);
        if (inputs == null) return false;
        var allowed = inputs[key.Length..].Split(',', StringSplitOptions.TrimEntries);
        var expected = settings.BindAddresses().ToHashSet();
        return settings.Listeners().All(port =>
            allowed.Contains(port.ContainerPort.ToString()) &&
            gateway["HostConfig"]?["PortBindings"]?[$"{port.ContainerPort}/tcp"] is JsonArray bindings &&
            bindings.Count == expected.Count &&
            bindings.All(b => b?["HostPort"]?.ToString() == port.ContainerPort.ToString()) &&
            expected.SetEquals(bindings.Select(b => b?["HostIp"]?.ToString() ?? "")));
    }

    public async Task<HomeLabProxyObservation> GetProxyObservationAsync(Guid id,CancellationToken ct = default)
    {
        var proxy = await dbContext.HomeLabInstallations.AsNoTracking().SingleAsync(i => i.Id == id && i.AppId == HomeLabProxySettings.AppId,ct);
        var config = DeserializeDictionary(proxy.ConfigurationJson);
        var observation = await dbContext.InfrastructureStates.AsNoTracking().SingleOrDefaultAsync(r => r.Key == "proxy-exit:" + id,ct);
        var report = new HomeLabProxyObservation(observation == null ? null : JsonSerializer.Deserialize<string>(observation.Json),
            observation?.UpdatedAtUtc,null,null,null,null);
        var settings = HomeLabProxySettings.Read(config);
        var container = await InspectContainerAsync(proxy.ContainerName,ct);
        if (container?["State"]?["Running"]?.GetValue<bool>() != true || container["Config"]?["Labels"]?["com.linuxmadesane.homelab.deployment"]?.ToString() != proxy.DeploymentId.ToString()) return report;
        var containerId = container["Id"]!.ToString();
        if (settings.CertificateHost.Length > 0)
        {
            var pem = await RunDockerAsync(["exec",containerId,"cat","/run/proxy/cert.pem"],"Read proxy certificate expiry",ct);
            if (pem.ExitCode == 0)
            {
                using var cert = X509Certificate2.CreateFromPem(pem.StandardOutput);
                report = report with { CertificateExpiryUtc = cert.NotAfter.ToUniversalTime() };
            }
        }
        var stats = await RunDockerAsync(["exec",containerId,"awk","-v",$"uid={HomeLabProxyPolicy.UserId(settings)}",
            "$4 == \"01\" && $8 == uid { n++ } END { print n+0 }","/proc/net/tcp","/proc/net/tcp6"],"Count established proxy sockets",ct);
        if (stats.ExitCode == 0 && int.TryParse(stats.StandardOutput.Trim(),out var active)) report = report with { ActiveConnections = active };
        var counters = await RunDockerAsync(["run","--rm","--read-only","--cap-drop","ALL","--cap-add","NET_ADMIN",
            "--network","container:" + containerId,"--entrypoint","nft",HomeLabProxySettings.Image,"-j","list","counters","inet",$"lms_proxy_{id:N}"],
            "Read proxy transfer counters",ct);
        if (counters.ExitCode == 0 && JsonNode.Parse(counters.StandardOutput)?["nftables"] is JsonArray entries)
        {
            foreach (var counter in entries.Select(e => e?["counter"]).OfType<JsonObject>())
            {
                if (counter["name"]?.ToString() == "client_rx") report = report with { ClientBytesReceived = counter["bytes"]?.GetValue<long>() };
                if (counter["name"]?.ToString() == "client_tx") report = report with { ClientBytesSent = counter["bytes"]?.GetValue<long>() };
            }
        }
        return report;
    }

    public async Task<IReadOnlyList<string>> TestProxyAsync(Guid id, CancellationToken ct = default)
    {
        var installation = await dbContext.HomeLabInstallations.SingleAsync(i => i.Id == id && i.AppId == HomeLabProxySettings.AppId,ct);
        var settings = HomeLabProxySettings.Read(DeserializeDictionary(installation.ConfigurationJson));
        var references = DeserializeDictionary(installation.SecretConfigurationJson);
        var password = references.TryGetValue("password",out var reference) ? await secretStore.ResolveSecretAsync(reference,ct) : null;
        var results = new List<string>();
        string? observedExit = null;
        var clients = settings.ClientAddresses().ToArray();
        if (clients.Length == 0) throw new InvalidOperationException("No IPv4 interface is available to test.");
        foreach (var clientAddress in clients)
        foreach (var listener in settings.Listeners())
        {
            var endpoint = $"{listener.Name} on {clientAddress}";
            var host = listener.Name == "https" ? settings.CertificateHost : clientAddress;
            var address = new UriBuilder(listener.Name,host,listener.ContainerPort).Uri;
            HttpClient Client(NetworkCredential? credentials)
            {
                // Preserve TLS SNI while pinning the socket to the configured interface.
                var handler = new SocketsHttpHandler
                {
                    Proxy = new WebProxy(address) { Credentials = credentials },
                    AllowAutoRedirect = false,
                    ConnectCallback = async (_, token) =>
                    {
                        var socket = new Socket(SocketType.Stream,ProtocolType.Tcp);
                        try
                        {
                            await socket.ConnectAsync(IPAddress.Parse(clientAddress),listener.ContainerPort,token);
                            return new NetworkStream(socket,ownsSocket:true);
                        }
                        catch { socket.Dispose(); throw; }
                    }
                };
                return new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(8) };
            }
            using var http = Client(settings.Username.Length > 0 ? new NetworkCredential(settings.Username,password) : null);
            bool authenticated = false;
            foreach (var target in new[] { "http://api.ipify.org", "https://api.ipify.org" })
            {
                try
                {
                    var body = await http.GetStringAsync(target,ct);
                    var ip = IPAddress.TryParse(body.Trim(),out var observed) ? observed.ToString() : throw new HttpRequestException();
                    authenticated = true;
                    if (target.StartsWith("https://")) observedExit = ip;
                    results.Add($"{endpoint} → {new Uri(target).Scheme.ToUpperInvariant()} passed · exit IP {ip}");
                }
                catch (Exception ex) when (ex is HttpRequestException || ex is OperationCanceledException && !ct.IsCancellationRequested)
                { results.Add($"{endpoint} → {new Uri(target).Scheme.ToUpperInvariant()} failed · check the client allowlist, routing and certificate."); }
            }
            if (settings.Username.Length > 0 && authenticated)
            {
                using var anonymous = Client(null);
                try
                {
                    using var response = await anonymous.GetAsync("http://api.ipify.org",HttpCompletionOption.ResponseHeadersRead,ct);
                    results.Add(response.StatusCode == HttpStatusCode.ProxyAuthenticationRequired
                        ? $"{endpoint} authentication passed · anonymous access rejected."
                        : $"{endpoint} authentication check failed · expected a proxy authentication challenge.");
                }
                catch (HttpRequestException ex) when (listener.Name == "socks5" && ex.HttpRequestError == HttpRequestError.ProxyTunnelError)
                { results.Add($"{endpoint} rejected the anonymous connection."); }
                catch (Exception ex) when (ex is HttpRequestException || ex is OperationCanceledException && !ct.IsCancellationRequested)
                { results.Add($"{endpoint} anonymous connection failed · authentication challenge could not be confirmed."); }
            }
        }
        if (observedExit != null && installation.NetworkMode.StartsWith("container:"))
        {
            var vpn = await ResolvePublicIpAsync(installation.NetworkMode[10..],ct);
            results.Add(vpn.PublicIp == null ? "Gateway exit IP unavailable." :
                vpn.PublicIp == observedExit ? $"Gateway exit verified · {observedExit}" : $"Gateway exit differs · proxy {observedExit}, gateway {vpn.PublicIp}");
        }
        if (observedExit != null)
        {
            var key = "proxy-exit:" + id;
            var json = JsonSerializer.Serialize(observedExit);
            var observedAt = DateTimeOffset.UtcNow;
            await dbContext.Database.ExecuteSqlInterpolatedAsync(
                $"INSERT INTO infrastructure_state (Key, Json, UpdatedAtUtc) VALUES ({key}, {json}, {observedAt}) ON CONFLICT(Key) DO UPDATE SET Json=excluded.Json, UpdatedAtUtc=excluded.UpdatedAtUtc",ct);
        }
        return results;
    }
}
