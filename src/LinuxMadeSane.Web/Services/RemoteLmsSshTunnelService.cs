// Copyright (c) 2026 LMS Developer. All rights reserved.
// Applicable licence and release scope: see LICENSE.md for details.

using System.Net;
using System.Security.Claims;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text.Json;
using LinuxMadeSane.Core.Abstractions;
using LinuxMadeSane.Core.Models;
using LinuxMadeSane.Infrastructure.Services;
using Microsoft.Extensions.DependencyInjection;
using Renci.SshNet;

namespace LinuxMadeSane.Web.Services;

public sealed class RemoteLmsSshTunnelService(
    IServiceScopeFactory scopeFactory,
    ManagedHostSshConnectionFactory sshConnectionFactory,
    IHttpClientFactory httpClientFactory,
    RemoteLmsRelayCaddyService relayCaddyService,
    ILogger<RemoteLmsSshTunnelService> logger) : IDisposable
{
    private const int RemoteLmsPort = 5080;
    private static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(12);
    private static readonly TimeSpan KeepAliveInterval = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan TunnelReadyTimeout = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan TunnelReadyAttemptTimeout = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan RelayDnsReadyTimeout = TimeSpan.FromSeconds(25);
    private static readonly TimeSpan RelayDnsReadyAttemptTimeout = TimeSpan.FromSeconds(3);
    private readonly SemaphoreSlim gate = new(1, 1);
    private readonly Dictionary<Guid, RemoteLmsSshTunnel> tunnels = [];
    private bool disposed;

    public async Task<RemoteLmsSshTunnelConnection> ConnectAsync(Guid hostId, string path = "/", CancellationToken cancellationToken = default)
    {
        using var scope = scopeFactory.CreateScope();
        if (scope.ServiceProvider.GetRequiredService<LmsManagementStore>().Enrolled(hostId))
        {
            if (!DirectLmsConnect.SafePath(path)) throw new InvalidOperationException("Invalid LMS path.");
            var peer = await scope.ServiceProvider.GetRequiredService<LmsManagementLinks>().ProbeAsync(hostId, cancellationToken)
                ?? throw new InvalidOperationException("Management connection was removed.");
            var uri = new Uri(new Uri(peer.Registration.Origin), path).AbsoluteUri;
            return new(hostId, peer.Offer.Host, peer.Registration.Origin, uri, uri, 0, false, DateTimeOffset.UtcNow);
        }
        return await WithTunnelAsync(hostId, (tunnel, reused) => BuildRelayConnectionAsync(tunnel, path, reused, cancellationToken), cancellationToken);
    }

    public async Task<RemoteLmsSshTunnelConnection> ConnectBrowserAsync(Guid hostId, ClaimsPrincipal? user, string browserOrigin,
        string path = "/", CancellationToken cancellationToken = default)
    {
        using var scope = scopeFactory.CreateScope();
        if (scope.ServiceProvider.GetRequiredService<LmsManagementStore>().Enrolled(hostId))
        {
            if (!DirectLmsConnect.SafePath(path))
                throw new InvalidOperationException("Choose a local LMS path.");
            var peer = await scope.ServiceProvider.GetRequiredService<LmsManagementLinks>().ProbeAsync(hostId, cancellationToken)
                ?? throw new InvalidOperationException("Management connection was removed.");
            var uri = new Uri(new Uri(peer.Registration.Origin), path).AbsoluteUri;
            var handoff = await scope.ServiceProvider.GetRequiredService<DirectLmsConnect>()
                .SignAsync(hostId, peer.Offer, path, user, browserOrigin, cancellationToken);
            return new(hostId, peer.Offer.Host, peer.Registration.Origin, uri, uri, 0, false, DateTimeOffset.UtcNow) { DirectHandoff = handoff };
        }
        return await WithTunnelAsync(hostId, async (tunnel, reused) =>
        {
            var direct = await TryDirectAsync(tunnel, path, reused, user, browserOrigin, cancellationToken);
            if (direct == null) return await BuildRelayConnectionAsync(tunnel, path, reused, cancellationToken);
            // A new forward was only needed for discovery. Preserve any pre-existing relay sessions.
            if (!reused)
            {
                tunnels.Remove(hostId);
                tunnel.Dispose();
            }
            return direct;
        }, cancellationToken);
    }

    public async Task<ApplicationUpdateStatus?> UpdateAsync(Guid hostId, CancellationToken token = default)
    {
        var connection = await WithTunnelAsync(hostId,
            (tunnel, _) => Task.FromResult(tunnel.ToConnection("/", false)), token);
        using var client = httpClientFactory.CreateClient();
        return await UpdateThroughTunnelAsync(client, new Uri(connection.BaseUrl), token);
    }

    public async Task<T> ShareDesktopAsync<T>(Guid hostId, string action, string? sessionId = null, DesktopShareLease? lease = null, CancellationToken token = default)
    {
        var connection = await WithTunnelAsync(hostId, (tunnel, _) => Task.FromResult(tunnel.ToConnection("/", false)), token);
        using var client = httpClientFactory.CreateClient(); client.Timeout = TimeSpan.FromMinutes(16);
        var grant = await IssueTunnelGrantAsync(client, connection.BaseUrl, "/", token);
        using var response = await client.PostAsJsonAsync(new Uri(new Uri(connection.BaseUrl), "/internal/lms-tunnel/desktop-share"),
            new DesktopShareRequest(grant.Token, action, sessionId, lease?.LeaseId, lease?.LeaseToken), token);
        if (response.StatusCode == HttpStatusCode.NotFound) throw new InvalidOperationException("Update this LMS host to use one-click console sharing.");
        if (!response.IsSuccessStatusCode)
        {
            var error = await response.Content.ReadFromJsonAsync<JsonElement>(cancellationToken: token);
            throw new InvalidOperationException(error.TryGetProperty("error", out var detail) ? detail.GetString() : "The target could not share its existing desktop.");
        }
        return await response.Content.ReadFromJsonAsync<T>(cancellationToken: token) ?? throw new InvalidOperationException("The target returned no sharing result.");
    }

    public async Task<DesktopHostAccessStatus> DesktopAccessAsync(Guid hostId, bool prepare, CancellationToken token = default)
    {
        var connection = await WithTunnelAsync(hostId, (tunnel, _) => Task.FromResult(tunnel.ToConnection("/", false)), token);
        using var client = httpClientFactory.CreateClient();
        var origin = new Uri(connection.BaseUrl);
        var grant = await IssueTunnelGrantAsync(client, connection.BaseUrl, "/", token);
        using var response = await client.PostAsJsonAsync(new Uri(origin, "/internal/lms-tunnel/desktop-access"), new DesktopHostAccessRequest(grant.Token, prepare), token);
        if (response.StatusCode == HttpStatusCode.NotFound) throw new InvalidOperationException("Update this LMS host to the current development release to use View desktop.");
        if (!response.IsSuccessStatusCode)
        {
            var error = await response.Content.ReadFromJsonAsync<JsonElement>(cancellationToken: token);
            throw new InvalidOperationException(error.TryGetProperty("error", out var detail) ? detail.GetString() : "The target LMS could not prepare its desktop.");
        }
        return await response.Content.ReadFromJsonAsync<DesktopHostAccessStatus>(cancellationToken: token) ?? throw new InvalidOperationException("The target LMS returned no desktop status.");
    }

    public async Task<HostConnectionTestResult> SetUpSshKeyAsync(ManagedHost host, string publicKey,
        Func<CancellationToken, Task<HostConnectionTestResult>> verify, Func<string, Task> progress,
        CancellationToken token = default)
    {
        await progress("Connecting to the target LMS using the existing SSH login…");
        var connection = await WithTunnelAsync(host.Id,
            (tunnel, _) => Task.FromResult(tunnel.ToConnection("/", false)), token);
        using var client = httpClientFactory.CreateClient();
        return await SetUpSshKeyThroughTunnelAsync(client, new Uri(connection.BaseUrl), host.Username, publicKey, verify, progress, token);
    }

    internal static async Task<HostConnectionTestResult> SetUpSshKeyThroughTunnelAsync(HttpClient client, Uri origin,
        string userName, string publicKey, Func<CancellationToken, Task<HostConnectionTestResult>> verify,
        Func<string, Task> progress, CancellationToken token = default)
    {
        async Task<RemoteSshKeySetupResponse> SendAsync(string action, Guid? trialId, CancellationToken cancellation)
        {
            var grant = await IssueTunnelGrantAsync(client, origin.ToString(), "/", cancellation);
            using var response = await client.PostAsJsonAsync(new Uri(origin, "/internal/lms-tunnel/ssh-key-setup"),
                new RemoteSshKeySetupRequest(grant.Token, action, userName, publicKey, trialId), cancellation);
            if (response.StatusCode == HttpStatusCode.NotFound)
                throw new InvalidOperationException("The target LMS needs an update before it can coordinate SSH key setup. Update this LMS host from Hosts, then retry. No SSH policy has been changed.");
            if (!response.IsSuccessStatusCode)
            {
                var error = await response.Content.ReadFromJsonAsync<JsonElement>(cancellationToken: cancellation);
                throw new InvalidOperationException(error.TryGetProperty("error", out var detail) ? detail.GetString() : "The target LMS could not complete SSH key setup.");
            }
            return await response.Content.ReadFromJsonAsync<RemoteSshKeySetupResponse>(cancellationToken: cancellation)
                ?? throw new InvalidOperationException("The target LMS returned no key setup result.");
        }

        Guid? pending = null;
        try
        {
            await progress("The target LMS is preparing the account’s key and login policy. Password access is preserved…");
            pending = (await SendAsync("begin", null, token)).TrialId;
            await progress("Testing a fresh SSH connection using only the new key…");
            var result = await verify(token);
            if (result.Status != LinuxMadeSane.Core.Enums.ConnectionTestStatus.Succeeded) return result;
            await progress("The target LMS is verifying the accepted key and saving its policy…");
            await SendAsync("confirm", pending, token);
            pending = null;
            return result;
        }
        finally
        {
            if (pending is { } id)
            {
                await progress("Restoring the target’s previous SSH settings…");
                using var rollback = new CancellationTokenSource(TimeSpan.FromSeconds(30));
                try { await SendAsync("revert", id, rollback.Token); }
                catch (Exception error)
                {
                    throw new InvalidOperationException("Key setup did not finish and immediate rollback could not be confirmed. The target LMS’s independent login-test timer will restore unconfirmed changes. Your saved host login is unchanged. " + error.Message, error);
                }
            }
        }
    }

    public async Task<RemotePortalRegistrationStatus> GetPortalRegistrationAsync(Guid hostId, CancellationToken token = default)
    {
        var connection = await WithTunnelAsync(hostId,
            (tunnel, _) => Task.FromResult(tunnel.ToConnection("/", false)), token);
        using var client = httpClientFactory.CreateClient();
        return await ReadPortalRegistrationAsync(client, new Uri(connection.BaseUrl), null, token);
    }

    public async Task<RemotePortalRegistrationStatus> RegisterWithPortalAsync(Guid hostId, Guid accountId,
        Func<Guid,Task<string>> issueCode, CancellationToken token = default)
    {
        var connection=await WithTunnelAsync(hostId,(tunnel,_)=>Task.FromResult(tunnel.ToConnection("/",false)),token);
        using var client=httpClientFactory.CreateClient();
        client.Timeout=TimeSpan.FromMinutes(4);
        return await RegisterThroughTunnelAsync(client,new Uri(connection.BaseUrl),accountId,issueCode,token);
    }

    internal static async Task<RemotePortalRegistrationStatus> ReadPortalRegistrationAsync(HttpClient client,Uri origin,string? code,CancellationToken token)
    {
        var grant=await IssueTunnelGrantAsync(client,origin.ToString(),"/",token);
        using var response=await client.PostAsJsonAsync(new Uri(origin,"/internal/lms-tunnel/portal-registration"),new RemotePortalRegistrationRequest(grant.Token,code),token);
        if(response.StatusCode==HttpStatusCode.NotFound) throw new InvalidOperationException("Update this host to the latest CE development build before registering it from Hosts.");
        if(!response.IsSuccessStatusCode) throw new InvalidOperationException("The remote LMS could not finish registration. Open its About > Licensing page to inspect the connector.");
        return await response.Content.ReadFromJsonAsync<RemotePortalRegistrationStatus>(cancellationToken:token) ?? throw new InvalidOperationException("The remote LMS returned no registration status.");
    }

    internal static async Task<RemotePortalRegistrationStatus> RegisterThroughTunnelAsync(HttpClient client,Uri origin,Guid accountId,
        Func<Guid,Task<string>> issueCode,CancellationToken token=default)
    {
        var current=await ReadPortalRegistrationAsync(client,origin,null,token);
        if(current.Registered)
        {
            if(current.OrganizationId!=accountId) throw new InvalidOperationException("This host belongs to another Portal account. Unregister it there before moving it.");
            return current with { Message="Already registered with this Portal account." };
        }
        var registered=await ReadPortalRegistrationAsync(client,origin,await issueCode(current.LocalInstanceId),token);
        if(registered.OrganizationId!=accountId) throw new InvalidOperationException("The host is registered with another Portal account; no account change was made.");
        return registered;
    }

    internal static async Task<ApplicationUpdateStatus?> UpdateThroughTunnelAsync(HttpClient client, Uri origin, CancellationToken token = default)
    {
            using var health = await client.GetAsync(new Uri(origin, "/healthz"), token);
            health.EnsureSuccessStatusCode();
            using var document = JsonDocument.Parse(await health.Content.ReadAsStringAsync(token));
            if (!document.RootElement.TryGetProperty("supportsManagedUpdates", out var supported) || supported.ValueKind != JsonValueKind.True)
                return null; // Older LMS: caller uses the existing SSH installer.
            var grant = await IssueTunnelGrantAsync(client, origin.ToString(), "/", token);
            using var response = await client.PostAsJsonAsync(new Uri(origin, "/internal/lms-tunnel/update"), new RemoteLmsUpdateRequest(grant.Token), token);
            response.EnsureSuccessStatusCode();
            var status = await response.Content.ReadFromJsonAsync<ApplicationUpdateStatus>(cancellationToken: token)
                ?? throw new InvalidOperationException("The remote LMS returned no update result.");
            if (status.State == ApplicationUpdateState.Failed)
                throw new InvalidOperationException($"Remote LMS update failed: {status.Summary} {status.Detail}");
            if (status.State == ApplicationUpdateState.UpToDate) return status;
            if (status.State is not ApplicationUpdateState.Installing and not ApplicationUpdateState.Completed)
                throw new InvalidOperationException($"The remote LMS did not start an update: {status.Summary} {status.Detail}");
            // A queued update is not a completed update. Verify the new running
            // version over the same SSH tunnel after the remote service restarts.
            var deadline = DateTimeOffset.UtcNow.AddMinutes(5);
            while (DateTimeOffset.UtcNow < deadline)
            {
                await Task.Delay(TimeSpan.FromSeconds(3), token);
                try
                {
                    using var attempt = CancellationTokenSource.CreateLinkedTokenSource(token);
                    attempt.CancelAfter(TimeSpan.FromSeconds(4));
                    using var result = await client.GetAsync(new Uri(origin, "/healthz"), attempt.Token);
                    result.EnsureSuccessStatusCode();
                    using var data = JsonDocument.Parse(await result.Content.ReadAsStringAsync(attempt.Token));
                    var version = data.RootElement.GetProperty("version").GetString() ?? "";
                    if (version == status.LatestVersion || version.StartsWith(status.LatestVersion + "-", StringComparison.Ordinal))
                        return status with { State = ApplicationUpdateState.Completed, CurrentVersion = version, Summary = "Update completed; remote LMS health verified." };
                }
                catch (Exception ex) when (!token.IsCancellationRequested && ex is HttpRequestException or OperationCanceledException or JsonException) { }
            }
            throw new InvalidOperationException("The remote LMS accepted the update, but its new running version could not be verified within five minutes. Open its terminal to inspect the updater; no second update was started.");
    }

    private async Task<T> WithTunnelAsync<T>(Guid hostId, Func<RemoteLmsSshTunnel, bool, Task<T>> action, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(disposed, this);

        await gate.WaitAsync(cancellationToken);
        try
        {
            if (tunnels.TryGetValue(hostId, out var existing))
            {
                if (existing.IsUsable)
                {
                    existing.Touch();
                    // An SSH transport can survive an LMS update/restart, but the
                    // remote in-memory login session cannot. Every Connect must
                    // refresh the relay and obtain a new one-time login grant.
                    return await action(existing, true);
                }

                tunnels.Remove(hostId);
                existing.Dispose();
                await relayCaddyService.RemoveAsync(hostId, cancellationToken);
            }

            var host = await LoadHostAsync(hostId, cancellationToken)
                ?? throw new InvalidOperationException("The selected LMS host is no longer registered.");
            var capabilities = ManagedHostCapabilities.Describe(host);
            if (!capabilities.IsLmsHost || capabilities.IsLocalLmsHost)
            {
                throw new InvalidOperationException("SSH tunnelling is only used for registered remote LMS hosts.");
            }

            var credentials = await ResolveCredentialsAsync(host, cancellationToken);
            var client = sshConnectionFactory.CreateSshClient(host, credentials, ConnectTimeout, KeepAliveInterval);
            var tunnelCreated = false;

            try
            {
                await Task.Run(client.Connect, cancellationToken);
                if (!client.IsConnected)
                {
                    throw new InvalidOperationException("The SSH tunnel could not connect to the remote host.");
                }

                var forwardedPort = StartForwardedPort(host, client);
                var tunnel = new RemoteLmsSshTunnel(host, client, forwardedPort);
                tunnels[host.Id] = tunnel;
                tunnelCreated = true;

                try
                {
                    return await action(tunnel, false);
                }
                catch
                {
                    tunnels.Remove(host.Id);
                    tunnel.Dispose();
                    await relayCaddyService.RemoveAsync(host.Id, cancellationToken);
                    throw;
                }
            }
            catch
            {
                if (!tunnelCreated)
                {
                    client.Dispose();
                }

                throw;
            }
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task<LmsPairingRequest> DescribeAccountLinkAsync(Guid hostId, ClaimsPrincipal? principal, string origin, CancellationToken token)
    {
        var user = LmsAccountPairings.Account(principal) ?? throw new InvalidOperationException("Sign in with your LMS passkey or authenticator to link an account.");
        await using var scope = scopeFactory.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var config = services.GetRequiredService<IConfiguration>();
        if (!config.GetValue("DirectConnect:Enabled", true) || !origin.StartsWith("https://", StringComparison.Ordinal))
            throw new InvalidOperationException("Account linking requires an HTTPS source with LMS Connect enabled.");

        var peer = await services.GetRequiredService<LmsManagementLinks>().ProbeAsync(hostId, token);
        var offer = peer?.Offer;
        if (offer == null)
        {
            var store = services.GetRequiredService<LmsAccountPairings>();
            offer = await DiscoverPublishedInstanceAsync(hostId,
                config[$"DirectConnect:TrustedDestinations:{hostId:N}"] ?? store.Pin(hostId, user), token);
        }
        var local = await services.GetRequiredService<LocalInstanceIdentityService>().GetOrCreateAsync(token);
        return new LmsPairingRequest(origin, user, local.PublicKeyFingerprint, offer.Fingerprint, DateTimeOffset.UtcNow.ToUnixTimeSeconds(), Guid.NewGuid());
    }

    internal Task<DirectOffer> DiscoverPublishedInstanceAsync(Guid hostId, string? pin, CancellationToken token) =>
        WithTunnelAsync(hostId, async (tunnel, reused) =>
        {
            using var control = httpClientFactory.CreateClient("direct-lms-control");
            using var probe = httpClientFactory.CreateClient("direct-lms-proof");
            return await DirectLmsConnect.VerifyEndpointAsync(control, new Uri(tunnel.ToConnection("/", reused).BaseUrl), probe, pin, token)
                ?? throw new InvalidOperationException("This server did not advertise a verified public LMS address.");
        }, token);

    private async Task<RemoteLmsSshTunnelConnection?> TryDirectAsync(RemoteLmsSshTunnel tunnel, string path, bool reused,
        ClaimsPrincipal? user, string? browserOrigin, CancellationToken token)
    {
        if (!DirectLmsConnect.SafePath(path)) return null;
        var connection = tunnel.ToConnection(path, reused);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(6));
        try
        {
            await using var scope = scopeFactory.CreateAsyncScope();
            var config = scope.ServiceProvider.GetRequiredService<IConfiguration>();
            if (!config.GetValue("DirectConnect:Enabled", true) || user?.Identity?.IsAuthenticated != true) return null;
            if (LmsAccountPairings.Account(user) is not Guid account) return null;
            var selectedPin = scope.ServiceProvider.GetRequiredService<LmsAccountPairings>().Pin(tunnel.Host.Id, account);
            if (string.IsNullOrWhiteSpace(selectedPin)) return null;
            var pin = config[$"DirectConnect:TrustedDestinations:{tunnel.Host.Id:N}"] ?? selectedPin;
            using var control = httpClientFactory.CreateClient("direct-lms-control");
            using var probe = httpClientFactory.CreateClient("direct-lms-proof");
            var offer = await DirectLmsConnect.VerifyEndpointAsync(control, new Uri(connection.BaseUrl), probe, pin, timeout.Token);
            if (offer == null) return null;
            var origin = new UriBuilder(Uri.UriSchemeHttps, offer.Host).Uri;
            var handoff = await scope.ServiceProvider.GetRequiredService<DirectLmsConnect>()
                .SignAsync(tunnel.Host.Id, offer, path, user, browserOrigin, token);
            if (!await DirectLmsConnect.CanUseHandoffAsync(control, new Uri(connection.BaseUrl), offer.Host,
                    browserOrigin, handoff, timeout.Token, offer.Challenge)) return null;
            var url = new Uri(origin, path).AbsoluteUri;
            return connection with { BaseUrl = origin.AbsoluteUri, LocalPort = 0, Url = url, TargetUrl = url, DirectHandoff = handoff };
        }
        catch (Exception ex) when (!token.IsCancellationRequested && ex is HttpRequestException or OperationCanceledException or JsonException)
        {
            logger.LogDebug("Direct LMS endpoint unavailable for {HostId}", tunnel.Host.Id);
            return null;
        }
    }

    private async Task<RemoteLmsSshTunnelConnection> BuildRelayConnectionAsync(
        RemoteLmsSshTunnel tunnel,
        string path,
        bool reused,
        CancellationToken cancellationToken)
    {
        var connection = tunnel.ToConnection(path, reused);
        var client = httpClientFactory.CreateClient();
        await WaitForForwardedLmsReadyAsync(
            client,
            new Uri(new Uri(connection.BaseUrl), "/healthz"),
            cancellationToken);

        var relay = await relayCaddyService.PublishAsync(
            tunnel.Host,
            tunnel.LocalPort,
            path,
            cancellationToken);
        await WaitForRelayPublicDnsReadyAsync(client, relay.Hostname, cancellationToken);
        return await AuthenticateRelayAsync(client, connection, relay.Hostname, path, cancellationToken);
    }

    internal static async Task<RemoteLmsSshTunnelConnection> AuthenticateRelayAsync(
        HttpClient client, RemoteLmsSshTunnelConnection connection, string hostname, string path,
        CancellationToken cancellationToken = default)
    {
        var grant = await IssueTunnelGrantAsync(client, connection.BaseUrl, path, cancellationToken);
        var consumeUrl = BuildRelayConsumeUrl(hostname, grant.Token);

        return connection with
        {
            TargetUrl = consumeUrl,
            Url = consumeUrl
        };
    }

    private static async Task<RemoteLmsTunnelGrantResponse> IssueTunnelGrantAsync(
        HttpClient client,
        string baseUrl,
        string path,
        CancellationToken cancellationToken)
    {
        var requestUri = new Uri(new Uri(baseUrl), "/internal/lms-tunnel/grants");
        using var response = await client.PostAsJsonAsync(
            requestUri,
            new RemoteLmsTunnelGrantRequest(RemoteLmsTunnelAccessService.NormalizeReturnUrl(path)),
            cancellationToken);

        if (!response.IsSuccessStatusCode)
        {
            throw new InvalidOperationException(
                $"The remote LMS did not create a tunnel login grant. Update the remote LMS package and try again. Response: {(int)response.StatusCode} {response.StatusCode}.");
        }

        return await response.Content.ReadFromJsonAsync<RemoteLmsTunnelGrantResponse>(cancellationToken)
               ?? throw new InvalidOperationException("The remote LMS returned an unreadable tunnel login grant.");
    }

    private static string BuildRelayConsumeUrl(string hostname, string token)
    {
        var builder = new UriBuilder(Uri.UriSchemeHttps, hostname)
        {
            Path = "/internal/lms-tunnel/consume",
            Query = $"token={Uri.EscapeDataString(token)}"
        };

        return builder.Uri.ToString();
    }

    private static async Task WaitForForwardedLmsReadyAsync(
        HttpClient client,
        Uri healthUri,
        CancellationToken cancellationToken)
    {
        Exception? lastException = null;
        var stopAt = DateTimeOffset.UtcNow.Add(TunnelReadyTimeout);
        for (var attempt = 1; DateTimeOffset.UtcNow < stopAt; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();

            using var request = new HttpRequestMessage(HttpMethod.Get, healthUri);
            request.Headers.UserAgent.ParseAdd("LinuxMadeSane-LmsTunnel/1.0");

            try
            {
                using var attemptCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                attemptCts.CancelAfter(TunnelReadyAttemptTimeout);
                using var response = await client.SendAsync(
                    request,
                    HttpCompletionOption.ResponseHeadersRead,
                    attemptCts.Token);
                if (response.IsSuccessStatusCode)
                {
                    return;
                }

                lastException = new InvalidOperationException(
                    $"Remote LMS health returned {(int)response.StatusCode} {response.StatusCode}.");
            }
            catch (Exception ex) when ((ex is HttpRequestException or TaskCanceledException or OperationCanceledException) &&
                                       !cancellationToken.IsCancellationRequested)
            {
                lastException = ex;
            }

            await Task.Delay(TimeSpan.FromMilliseconds(Math.Min(300 + (attempt * 150), 900)), cancellationToken);
        }

        throw new InvalidOperationException(
            "The SSH tunnel opened, but the remote LMS web service did not become ready on port 5080.",
            lastException);
    }

    private static async Task WaitForRelayPublicDnsReadyAsync(
        HttpClient client,
        string hostname,
        CancellationToken cancellationToken)
    {
        Exception? lastException = null;
        var stopAt = DateTimeOffset.UtcNow.Add(RelayDnsReadyTimeout);
        for (var attempt = 1; DateTimeOffset.UtcNow < stopAt; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();

            try
            {
                if (!await HasCloudflareDnsAddressAsync(client, hostname, cancellationToken))
                {
                    lastException = new InvalidOperationException(
                        $"Cloudflare DNS has not published an IPv4 record for {hostname} yet.");
                }
                else if (await HasLocalIpv4AddressAsync(hostname, cancellationToken))
                {
                    return;
                }
                else
                {
                    lastException = new InvalidOperationException(
                        $"Cloudflare DNS is ready for {hostname}, but this machine's resolver cannot see it yet.");
                }
            }
            catch (Exception ex) when ((ex is HttpRequestException or JsonException or SocketException or TaskCanceledException or OperationCanceledException) &&
                                       !cancellationToken.IsCancellationRequested)
            {
                lastException = ex;
            }

            await Task.Delay(TimeSpan.FromMilliseconds(Math.Min(600 + (attempt * 250), 1500)), cancellationToken);
        }

        throw new InvalidOperationException(
            $"Cloudflare DNS was created for {hostname}, but it is not visible yet. Wait a few seconds and try Connect again. If your browser already opened a DNS error page, flush the client DNS cache or wait for the cached resolver answer to expire.",
            lastException);
    }

    private static async Task<bool> HasCloudflareDnsAddressAsync(
        HttpClient client,
        string hostname,
        CancellationToken cancellationToken)
    {
        var requestUri = new Uri(
            $"https://cloudflare-dns.com/dns-query?name={Uri.EscapeDataString(hostname)}&type=A");
        using var request = new HttpRequestMessage(HttpMethod.Get, requestUri);
        request.Headers.Accept.ParseAdd("application/dns-json");
        request.Headers.UserAgent.ParseAdd("LinuxMadeSane-LmsTunnel/1.0");

        using var attemptCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        attemptCts.CancelAfter(RelayDnsReadyAttemptTimeout);
        using var response = await client.SendAsync(
            request,
            HttpCompletionOption.ResponseHeadersRead,
            attemptCts.Token);
        if (!response.IsSuccessStatusCode)
        {
            return false;
        }

        await using var stream = await response.Content.ReadAsStreamAsync(attemptCts.Token);
        using var document = await JsonDocument.ParseAsync(stream, cancellationToken: attemptCts.Token);
        var root = document.RootElement;
        if (!root.TryGetProperty("Status", out var status) || status.GetInt32() != 0)
        {
            return false;
        }

        if (!root.TryGetProperty("Answer", out var answers) || answers.ValueKind != JsonValueKind.Array)
        {
            return false;
        }

        foreach (var answer in answers.EnumerateArray())
        {
            if (answer.TryGetProperty("type", out var type) &&
                type.GetInt32() == 1 &&
                answer.TryGetProperty("data", out var data) &&
                IPAddress.TryParse(data.GetString(), out var address) &&
                address.AddressFamily == AddressFamily.InterNetwork)
            {
                return true;
            }
        }

        return false;
    }

    private static async Task<bool> HasLocalIpv4AddressAsync(
        string hostname,
        CancellationToken cancellationToken)
    {
        var addresses = await Dns.GetHostAddressesAsync(
            hostname,
            AddressFamily.InterNetwork,
            cancellationToken);
        return addresses.Length > 0;
    }

    public void Dispose()
    {
        if (disposed)
        {
            return;
        }

        disposed = true;
        gate.Dispose();
        try
        {
            relayCaddyService.ClearAsync(CancellationToken.None).GetAwaiter().GetResult();
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not clear remote LMS Caddy relay routes during shutdown.");
        }

        foreach (var tunnel in tunnels.Values)
        {
            tunnel.Dispose();
        }

        tunnels.Clear();
    }

    private async Task<ManagedHost?> LoadHostAsync(Guid hostId, CancellationToken cancellationToken)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<IManagedHostStore>();
        return await store.GetAsync(hostId, cancellationToken);
    }

    private async Task<ManagedHostSshCredentials> ResolveCredentialsAsync(
        ManagedHost host,
        CancellationToken cancellationToken)
    {
        try
        {
            return await sshConnectionFactory.ResolveStoredCredentialsAsync(host, cancellationToken);
        }
        catch (InvalidOperationException ex)
        {
            throw new InvalidOperationException(
                "Save working SSH credentials for this LMS host before connecting through an SSH tunnel.",
                ex);
        }
    }

    private ForwardedPortLocal StartForwardedPort(ManagedHost host, SshClient client)
    {
        Exception? lastError = null;

        for (var attempt = 0; attempt < 5; attempt++)
        {
            var localPort = AllocateLoopbackPort();
            var forwardedPort = new ForwardedPortLocal(
                IPAddress.Loopback.ToString(),
                (uint)localPort,
                IPAddress.Loopback.ToString(),
                RemoteLmsPort);

            forwardedPort.Exception += (_, args) =>
            {
                logger.LogWarning(
                    args.Exception,
                    "Remote LMS SSH tunnel for host {HostId} hit a forwarding error.",
                    host.Id);
            };

            try
            {
                client.AddForwardedPort(forwardedPort);
                forwardedPort.Start();
                logger.LogDebug(
                    "Remote LMS SSH tunnel for host {HostId} is listening on 127.0.0.1:{LocalPort}.",
                    host.Id,
                    localPort);
                return forwardedPort;
            }
            catch (Exception ex) when (ex is SocketException or InvalidOperationException)
            {
                lastError = ex;
                try
                {
                    if (forwardedPort.IsStarted)
                    {
                        forwardedPort.Stop();
                    }

                    client.RemoveForwardedPort(forwardedPort);
                }
                catch
                {
                    // Best effort cleanup before trying another local port.
                }

                forwardedPort.Dispose();
            }
        }

        throw new InvalidOperationException(
            "Linux Made Sane could not reserve a local port for the SSH tunnel.",
            lastError);
    }

    private static int AllocateLoopbackPort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            return ((IPEndPoint)listener.LocalEndpoint).Port;
        }
        finally
        {
            listener.Stop();
        }
    }

    private sealed class RemoteLmsSshTunnel(
        ManagedHost host,
        SshClient client,
        ForwardedPortLocal forwardedPort) : IDisposable
    {
        public ManagedHost Host { get; } = host;

        public bool IsUsable => client.IsConnected && forwardedPort.IsStarted;

        public int LocalPort => checked((int)forwardedPort.BoundPort);

        private DateTimeOffset LastUsedUtc { get; set; } = DateTimeOffset.UtcNow;

        public void Touch() => LastUsedUtc = DateTimeOffset.UtcNow;

        public RemoteLmsSshTunnelConnection ToConnection(string path, bool reused)
        {
            var baseUri = new UriBuilder(Uri.UriSchemeHttp, IPAddress.Loopback.ToString(), LocalPort, "/").Uri;
            var targetUri = BuildTargetUri(baseUri, path);
            return new RemoteLmsSshTunnelConnection(
                Host.Id,
                Host.Name,
                baseUri.ToString(),
                targetUri.ToString(),
                targetUri.ToString(),
                LocalPort,
                reused,
                LastUsedUtc);
        }

        public void Dispose()
        {
            try
            {
                if (forwardedPort.IsStarted)
                {
                    forwardedPort.Stop();
                }
            }
            catch
            {
            }

            forwardedPort.Dispose();
            client.Dispose();
        }

        private static Uri BuildTargetUri(Uri baseUri, string? path)
        {
            var trimmedPath = string.IsNullOrWhiteSpace(path) ? "/" : path.Trim();
            if (!trimmedPath.StartsWith('/'))
            {
                trimmedPath = "/" + trimmedPath;
            }

            return new Uri(baseUri, trimmedPath);
        }

    }
}

public sealed record RemoteLmsTunnelGrantRequest(string? ReturnUrl);

public sealed record RemoteLmsTunnelGrantResponse(string Token, DateTimeOffset ExpiresAtUtc);

public sealed record RemoteLmsSshTunnelConnection(
    Guid HostId,
    string HostName,
    string BaseUrl,
    string TargetUrl,
    string Url,
    int LocalPort,
    bool Reused,
    DateTimeOffset LastUsedUtc)
{
    public DirectPost? DirectHandoff { get; init; }
}

public sealed record RemoteLmsUpdateRequest(string Token);

public sealed record RemotePortalRegistrationRequest(string Token, string? Code);
public sealed record RemotePortalRegistrationStatus(Guid LocalInstanceId, Guid? OrganizationId, Guid? InstanceId, bool Registered, string Message);
