// Copyright (c) 2026 LMS Developer. All rights reserved.
// Applicable licence and release scope: see LICENSE.md for details.

using System.Collections.Concurrent;
using System.Net;
using System.Security.Claims;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text.Json;
using LinuxMadeSane.Core.Versioning;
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
    // One slow destination must not queue every other browser connection behind it.
    private readonly ConcurrentDictionary<Guid, SemaphoreSlim> gates = new();
    private readonly ConcurrentDictionary<Guid, RemoteLmsSshTunnel> tunnels = new();
    private bool disposed;

    public async Task<RemoteLmsSshTunnelConnection> ConnectAsync(Guid hostId, string path = "/", CancellationToken cancellationToken = default)
    {
        using var scope = scopeFactory.CreateScope();
        var management = scope.ServiceProvider.GetRequiredService<LmsManagementStore>();
        if (management.Enrolled(hostId))
        {
            if (!DirectLmsConnect.SafePath(path)) throw new InvalidOperationException("Invalid LMS path.");
            var peer = await scope.ServiceProvider.GetRequiredService<LmsManagementLinks>().ProbeAsync(hostId, cancellationToken)
                ?? throw new InvalidOperationException("Management connection was removed.");
            var uri = new Uri(new Uri(peer.Registration.Origin), path).AbsoluteUri;
            return new(hostId, peer.Offer.Host, peer.Registration.Origin, uri, uri, 0, false, DateTimeOffset.UtcNow);
        }
        return await WithTunnelAsync(hostId, (tunnel, reused) => BuildRelayConnectionAsync(tunnel, path, reused, cancellationToken), cancellationToken);
    }

    public Task<RemoteLmsSshTunnelConnection> ConnectBrowserAsync(Guid hostId, ClaimsPrincipal? user, string browserOrigin,
        string path = "/", CancellationToken cancellationToken = default) =>
        ConnectBrowserCoreAsync(hostId, user, browserOrigin, path, false, cancellationToken);

    internal async Task<RemoteLmsSshTunnelConnection> ConnectBrowserCoreAsync(Guid hostId, ClaimsPrincipal? user,
        string browserOrigin, string path, bool hasStoredSsh, CancellationToken cancellationToken,
        bool trustedSource = false, bool requestChoice = false, bool relayOnly = false,
        ManagementRegistration? localRegistration = null)
    {
        using var scope = scopeFactory.CreateScope();
        var management = scope.ServiceProvider.GetRequiredService<LmsManagementStore>();
        if (localRegistration != null || management.Enrolled(hostId))
        {
            if (!DirectLmsConnect.SafePath(path))
                throw new InvalidOperationException("Choose a local LMS path.");
            var peer = await scope.ServiceProvider.GetRequiredService<LmsManagementLinks>().ProbeAsync(hostId, cancellationToken)
                ?? throw new InvalidOperationException("Management connection was removed.");
            var uri = new Uri(new Uri(peer.Registration.Origin), path).AbsoluteUri;
            // Private peers keep the verified account handoff, or sign in at the peer itself.
            // A stale relay request must never override the server's network decision.
            if (localRegistration != null && peer.Registration != localRegistration)
                throw new InvalidOperationException("Management connection changed.");
            if (localRegistration != null) relayOnly = false;
            var accountTrust = peer.Offer.SupportsAccountPairing && !relayOnly ? peer.Registration : null;
            var handoff = relayOnly ? null : await scope.ServiceProvider.GetRequiredService<DirectLmsConnect>()
                .SignAsync(hostId, peer.Offer, path, user, browserOrigin, cancellationToken, accountTrust);
            if (localRegistration != null)
                return new(hostId, peer.Offer.Host, peer.Registration.Origin, uri, uri, 0, false, DateTimeOffset.UtcNow)
                {
                    DirectHandoff = handoff,
                    LocalSignIn = handoff == null && accountTrust != null && LanBrowserConnect.IsAuthority(peer.Offer.Host)
                        ? "source" : null
                };
            if (handoff == null && accountTrust != null && requestChoice &&
                !(trustedSource && hasStoredSsh && management.PairedHostname(hostId, browserOrigin) != null))
            {
                if (LmsAccountPairings.Account(user) == null || !browserOrigin.StartsWith("https://", StringComparison.Ordinal))
                    throw new DirectAccessChoice(peer.Offer.Host, "signin");
                throw new DirectAccessChoice(peer.Offer.Host, "trust");
            }
            if (relayOnly && !hasStoredSsh) throw new DirectAccessChoice(peer.Offer.Host, "noRelay");
            // A management check alone never grants a browser session. Keep explicit account choices,
            // otherwise use the saved SSH authority only after proving both routes reach the same instance.
            if (handoff is null && hasStoredSsh &&
                (relayOnly || !(LmsAccountPairings.Account(user) is Guid account &&
                  scope.ServiceProvider.GetRequiredService<LmsAccountPairings>().Pin(hostId, account) != null)))
            {
                return await WithTunnelAsync(hostId, async (tunnel, reused) =>
                {
                    using var client = httpClientFactory.CreateClient("direct-lms-control");
                    var origin = new Uri(tunnel.ToConnection("/", reused).BaseUrl);
                    await VerifyRegisteredTunnelAsync(client, origin, peer.Registration.Fingerprint, cancellationToken);
                    if (relayOnly) return await BuildRelayConnectionAsync(tunnel, path, reused, cancellationToken);
                    var launched = await TryDirectAsync(tunnel, path, reused, user, browserOrigin, cancellationToken,
                        peer.Registration.Fingerprint, trustedSource, requestChoice);
                    if (launched != null) return launched;
                    return await BuildRelayConnectionAsync(tunnel, path, reused, cancellationToken);
                }, cancellationToken);
            }
            return new(hostId, peer.Offer.Host, peer.Registration.Origin, uri, uri, 0, false, DateTimeOffset.UtcNow) { DirectHandoff = handoff };
        }
        return await WithTunnelAsync(hostId, async (tunnel, reused) =>
        {
            if (relayOnly) return await BuildRelayConnectionAsync(tunnel, path, reused, cancellationToken);
            var direct = await TryDirectAsync(tunnel, path, reused, user, browserOrigin, cancellationToken,
                null, trustedSource && hasStoredSsh, requestChoice);
            if (direct == null) return await BuildRelayConnectionAsync(tunnel, path, reused, cancellationToken);
            // A new forward was only needed for discovery. Preserve any pre-existing relay sessions.
            if (!reused)
            {
                tunnels.TryRemove(hostId, out var removed);
                tunnel.Dispose();
            }
            return direct;
        }, cancellationToken);
    }

    internal async Task<RemoteLmsSshTunnelConnection> OpenLanFallbackAsync(ManagedHost host,
        ManagementRegistration? registration, string path, CancellationToken token)
    {
        using var scope = scopeFactory.CreateScope();
        var management = scope.ServiceProvider.GetRequiredService<LmsManagementStore>();
        if (registration != null)
        {
            try
            {
                var peer = await scope.ServiceProvider.GetRequiredService<LmsManagementLinks>().ProbeAsync(host.Id, token);
                if (peer?.Registration != registration) throw new InvalidOperationException("Management connection changed.");
            }
            catch (Exception error) when (HostBrowserConnect.TransportUnavailable(error, token))
            {
                // The independent SSH login must still prove the stored LMS fingerprint below.
            }
        }
        return await WithTunnelAsync(host.Id, async (tunnel, reused) =>
        {
            if (tunnel.Host.Hostname != host.Hostname || tunnel.Host.Port != host.Port ||
                tunnel.Host.Username != host.Username || management.Get(false, host.Id)?.Registration != registration)
                throw new InvalidOperationException("Host connection changed. Reopen Connect.");
            if (registration != null)
            {
                using var client = httpClientFactory.CreateClient("direct-lms-control");
                await VerifyRegisteredTunnelAsync(client, new Uri(tunnel.ToConnection("/", reused).BaseUrl),
                    registration.Fingerprint, token);
            }
            return await BuildRelayConnectionAsync(tunnel, path, reused, token, lanFallback: true);
        }, token);
    }

    // The check consumes its own grant. It cannot be reused for installation.
    public async Task<LmsHostUpdateAvailability> CheckRemoteUpdaterAsync(Guid hostId, CancellationToken token)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(TimeSpan.FromSeconds(45));
        var connection = await WithTunnelAsync(hostId,
            (tunnel, _) => Task.FromResult(tunnel.ToConnection("/", false)), limit.Token);
        using var client = httpClientFactory.CreateClient();
        var origin = new Uri(connection.BaseUrl);
        var body = await client.GetStringAsync(new Uri(origin, "/healthz"), limit.Token);
        using var document = JsonDocument.Parse(body);
        var health = document.RootElement;
        var version = LmsHostUpdateAvailabilityService.TryReadHealthVersion(body);
        var channel = health.TryGetProperty("releaseChannel", out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() : null;
        var original = IsExistingUpdater(health, version, channel);
        if (version.Length == 0 || channel == null ||
            !health.TryGetProperty("supportsManagedUpdates", out var supported) || supported.ValueKind != JsonValueKind.True ||
            !original && (channel is not ("stable" or "preview") ||
                !health.TryGetProperty("signedCeUpdates", out var flag) || flag.ValueKind != JsonValueKind.True))
            throw new InvalidOperationException("Check this server’s release settings.");
        var result = await CheckExistingUpdaterAsync(client, origin, version, channel, limit.Token, original);
        return new(hostId, result.IsUpdateAvailable ? LmsHostUpdateAvailabilityState.UpdateAvailable : LmsHostUpdateAvailabilityState.Current,
            version, result.LatestVersion, result.IsUpdateAvailable ? $"Available on this host: {result.LatestVersion}" : $"Installed: {version}")
            { UsesExistingUpdater = original, ReleaseChannel = channel };
    }

    public async Task<ApplicationUpdateStatus?> UpdateAsync(Guid hostId, CancellationToken token = default, bool allowExistingUpdater = false)
    {
        var connection = await WithTunnelAsync(hostId,
            (tunnel, _) => Task.FromResult(tunnel.ToConnection("/", false)), token);
        using var client = httpClientFactory.CreateClient();
        return await UpdateThroughTunnelAsync(client, new Uri(connection.BaseUrl), token, allowExistingUpdater);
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
        Func<CancellationToken, Task<HostConnectionTestResult>> verify, Func<string, bool, Task> progress,
        CancellationToken token = default)
    {
        await progress("Connecting to the target LMS using the existing SSH login…", true);
        // Keep this short-lived forward private and alive through confirmation or rollback.
        // Browser requests may hold the shared forward lock or retire a cached tunnel.
        using var connect = CancellationTokenSource.CreateLinkedTokenSource(token);
        connect.CancelAfter(TimeSpan.FromSeconds(18));
        RemoteLmsSshTunnel tunnel;
        try
        {
            var current = await LoadHostAsync(host.Id, connect.Token);
            if (current == null || current.Hostname != host.Hostname || current.Port != host.Port || current.Username != host.Username ||
                ManagedHostCapabilities.Describe(current) is not { IsLmsHost: true, IsLocalLmsHost: false })
                throw new InvalidOperationException("The host connection changed. Reopen key setup.");
            tunnel = await OpenTunnelAsync(current, connect.Token);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new TimeoutException("The saved SSH connection timed out. No key was installed.");
        }
        using (tunnel)
        using (var client = httpClientFactory.CreateClient("direct-lms-control"))
        {
            // A pooled loopback connection must not outlive this one-off SSH forward.
            client.DefaultRequestHeaders.ConnectionClose = true;
            var origin = new Uri(tunnel.ToConnection("/", false).BaseUrl);
            return await SetUpSshKeyThroughTunnelAsync(client, origin, host.Username, publicKey, verify, progress, token);
        }
    }

    internal static async Task<HostConnectionTestResult> SetUpSshKeyThroughTunnelAsync(HttpClient client, Uri origin,
        string userName, string publicKey, Func<CancellationToken, Task<HostConnectionTestResult>> verify,
        Func<string, bool, Task> progress, CancellationToken token = default, TimeSpan? confirmationLimit = null)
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
                var message = error.TryGetProperty("error", out var detail) ? detail.GetString() : null;
                if (action == "begin" && message?.StartsWith("The target SSH service must be active with valid settings. unknown option -- V", StringComparison.Ordinal) == true)
                    throw new InvalidOperationException("The target LMS tried an unsupported SSH version check. Update LMS on the target from Hosts, then retry key setup. Your saved login is unchanged.");
                if (action == "confirm" && message?.StartsWith("Verify a fresh login for the user credential trial failed: Command timed out", StringComparison.Ordinal) == true)
                    throw new InvalidOperationException("SSH accepted the key, but the target LMS timed out checking its log. Update LMS on the target from Hosts, then retry. Your saved login is unchanged.");
                throw new InvalidOperationException(message ?? "The target LMS could not complete SSH key setup.");
            }
            var result = await response.Content.ReadFromJsonAsync<RemoteSshKeySetupResponse>(cancellationToken: cancellation)
                ?? throw new InvalidOperationException("The target LMS returned no key setup result.");
            if (result.TrialId == Guid.Empty || (trialId.HasValue && result.TrialId != trialId))
                throw new InvalidOperationException("The target returned a different login test. The key was not saved.");
            return result;
        }

        Guid? pending = null;
        var stage = "preparing the key on the target";
        try
        {
            await progress("Preparing the key on the target. Existing password access is preserved…", true);
            using var prepare = CancellationTokenSource.CreateLinkedTokenSource(token);
            prepare.CancelAfter(TimeSpan.FromSeconds(40));
            pending = (await SendAsync("begin", null, prepare.Token)).TrialId;
            stage = "testing the new SSH login";
            await progress("Testing a fresh SSH connection using only the new key…", true);
            using var test = CancellationTokenSource.CreateLinkedTokenSource(token);
            test.CancelAfter(TimeSpan.FromSeconds(15));
            var result = await verify(test.Token).WaitAsync(test.Token);
            test.Token.ThrowIfCancellationRequested();
            if (result.Status != LinuxMadeSane.Core.Enums.ConnectionTestStatus.Succeeded) return result;
            stage = "confirming the accepted key on the target";
            await progress("SSH login passed. Waiting for the target to confirm the key (up to 25 seconds)…", false);
            token.ThrowIfCancellationRequested();
            using var confirm = new CancellationTokenSource(confirmationLimit ?? TimeSpan.FromSeconds(25));
            await SendAsync("confirm", pending, confirm.Token);
            pending = null;
            return result;
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new TimeoutException($"Timed out while {stage}. The saved login is unchanged. Any unconfirmed trial expires automatically.");
        }
        finally
        {
            if (pending is { } id)
            {
                await progress("Asking the target to undo the unconfirmed key change…", false);
                using var rollback = new CancellationTokenSource(TimeSpan.FromSeconds(12));
                try { await SendAsync("revert", id, rollback.Token); }
                catch (Exception error)
                {
                    throw new InvalidOperationException($"Key setup stopped while {stage} and immediate rollback could not be confirmed. The target LMS’s independent login-test timer will restore unconfirmed changes. Your saved host login is unchanged.", error);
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

    internal static bool IsExistingUpdater(JsonElement health, string installed, string? channel) =>
        health.ValueKind == JsonValueKind.Object && !health.TryGetProperty("signedCeUpdates", out _) &&
        health.TryGetProperty("supportsManagedUpdates", out var managed) && managed.ValueKind == JsonValueKind.True &&
        channel is "stable" or "development" && ApplicationUpdateVersionComparer.BuildType(installed) == "Legacy";

    internal sealed record ExistingUpdateCheck(string CurrentVersion, string LatestVersion, string Channel,
        bool IsUpdateAvailable, bool CheckSucceeded);

    internal static async Task<ExistingUpdateCheck> CheckExistingUpdaterAsync(HttpClient client, Uri origin,
        string installed, string channel, CancellationToken token, bool original = true)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(35));
        var grant = await IssueTunnelGrantAsync(client, origin.ToString(), "/", deadline.Token);
        using var response = await client.PostAsJsonAsync(new Uri(origin, "/internal/lms-tunnel/update/check"),
            new RemoteLmsUpdateRequest(grant.Token), deadline.Token);
        response.EnsureSuccessStatusCode();
        var check = await response.Content.ReadFromJsonAsync<ExistingUpdateCheck>(cancellationToken: deadline.Token);
        if (check is not { CheckSucceeded: true } || check.CurrentVersion != installed || check.Channel != channel || string.IsNullOrWhiteSpace(check.LatestVersion))
            throw new InvalidOperationException("The host could not verify its own channel. Open Updates on that host for details.");
        if (!original)
        {
            if (check.IsUpdateAvailable && (!ApplicationUpdateVersionComparer.IsRelease(check.LatestVersion,
                channel == "preview" ? CeChannel.Preview : CeChannel.Stable) ||
                !ApplicationUpdateVersionComparer.IsNewer(check.LatestVersion, installed)))
                throw new InvalidOperationException("The remote server reported an incompatible release.");
            return check;
        }
        if (check.IsUpdateAvailable && (ApplicationUpdateVersionComparer.BuildType(check.LatestVersion) != "Legacy" ||
            !ApplicationUpdateVersionComparer.IsNewer(check.LatestVersion, installed)))
            throw new InvalidOperationException("The host did not offer a newer date build for its existing channel.");
        if (!check.IsUpdateAvailable && (ApplicationUpdateVersionComparer.BuildType(check.LatestVersion) != "Legacy" ||
             ApplicationUpdateVersionComparer.IsNewer(check.LatestVersion, installed)))
            throw new InvalidOperationException("The host found a newer release but no eligible package. Check its edition and processor.");
        return check;
    }

    internal static async Task<ApplicationUpdateStatus?> UpdateThroughTunnelAsync(HttpClient client, Uri origin, CancellationToken token = default, bool allowExistingUpdater = false)
    {
            using var health = await client.GetAsync(new Uri(origin, "/healthz"), token);
            health.EnsureSuccessStatusCode();
            using var document = JsonDocument.Parse(await health.Content.ReadAsStringAsync(token));
            if (!document.RootElement.TryGetProperty("supportsManagedUpdates", out var supported) || supported.ValueKind != JsonValueKind.True)
                throw new InvalidOperationException("Install the signed CE updater from the host console first.");
            var installed = LmsHostUpdateAvailabilityService.TryReadHealthVersion(document.RootElement.GetRawText());
            var channel = document.RootElement.TryGetProperty("releaseChannel", out var track) && track.ValueKind == JsonValueKind.String
                ? track.GetString() : null;
            string? expectedVersion = null;
            if (document.RootElement.TryGetProperty("signedCeUpdates", out var signed))
            {
                if (signed.ValueKind != JsonValueKind.True || channel is not ("stable" or "preview") || installed.Length == 0)
                    throw new InvalidOperationException("Cannot verify this host’s signed update settings. Check its release channel.");
                if (document.RootElement.TryGetProperty("allowsManagedInstallation", out var allowed) && allowed.ValueKind != JsonValueKind.True)
                    throw new InvalidOperationException("Remote installation is disabled on this host.");
            }
            else
            {
                // Only an explicit Hosts action on a pre-transition CE server can use its
                // original managed protocol. Never retry a failed signed update here.
                if (!allowExistingUpdater || !IsExistingUpdater(document.RootElement, installed, channel))
                    throw new InvalidOperationException("The host did not report a recognised LMS update protocol. Refresh Hosts and check the installed version.");
                var check = await CheckExistingUpdaterAsync(client, origin, installed, channel!, token);
                if (!check.IsUpdateAvailable)
                    return new ApplicationUpdateStatus(ApplicationUpdateState.UpToDate, "No newer LMS release on this host’s channel.",
                        $"The host checked its own {channel} channel.", installed, check.LatestVersion, false,
                        "community", "", "", "", false, false, 0, 100, DateTimeOffset.UtcNow, null, null, []) { Channel = channel! };
                expectedVersion = check.LatestVersion;
            }
            var grant = await IssueTunnelGrantAsync(client, origin.ToString(), "/", token);
            using var response = await client.PostAsJsonAsync(new Uri(origin, "/internal/lms-tunnel/update"), new RemoteLmsUpdateRequest(grant.Token), token);
            response.EnsureSuccessStatusCode();
            var status = await response.Content.ReadFromJsonAsync<ApplicationUpdateStatus>(cancellationToken: token)
                ?? throw new InvalidOperationException("The remote LMS returned no update result.");
            if (status.State == ApplicationUpdateState.Failed)
                throw new InvalidOperationException($"Remote LMS update failed: {status.Summary} {status.Detail}");
            if (expectedVersion != null && (status.CurrentVersion != installed || status.Channel != channel ||
                status.LatestVersion != expectedVersion || status.Edition != "community"))
                throw new InvalidOperationException("The host returned a different release after accepting the request. Check its running version before retrying.");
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
                    if (version == status.LatestVersion && LmsHostUpdateAvailabilityService.TryReadHealthVersion(data.RootElement.GetRawText()) == version &&
                        (expectedVersion == null || data.RootElement.GetProperty("releaseChannel").GetString() == channel))
                        return status with { State = ApplicationUpdateState.Completed, CurrentVersion = version, Summary = "Update completed; remote LMS health verified." };
                }
                catch (Exception ex) when (!token.IsCancellationRequested && ex is HttpRequestException or OperationCanceledException or JsonException) { }
            }
            throw new InvalidOperationException("The remote LMS accepted the update, but its new running version could not be verified within five minutes. Open its terminal to inspect the updater; no second update was started.");
    }

    private async Task<T> WithTunnelAsync<T>(Guid hostId, Func<RemoteLmsSshTunnel, bool, Task<T>> action, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(disposed, this);

        var gate = gates.GetOrAdd(hostId, static _ => new SemaphoreSlim(1, 1));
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
                    try { return await action(existing, true); }
                    catch (StaleRelayException) when (!cancellationToken.IsCancellationRequested)
                    {
                        // Only a failed readiness check can trigger a rebuild. Never replay a grant or operation.
                        logger.LogWarning("Rebuilding an unresponsive LMS forward for host {HostId}", hostId);
                    }
                }

                tunnels.TryRemove(hostId, out var removed);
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

            var tunnel = await OpenTunnelAsync(host, cancellationToken);
            tunnels[host.Id] = tunnel;
            try
            {
                return await action(tunnel, false);
            }
            catch
            {
                tunnels.TryRemove(host.Id, out _);
                tunnel.Dispose();
                await relayCaddyService.RemoveAsync(host.Id, cancellationToken);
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

    internal static async Task VerifyRegisteredTunnelAsync(HttpClient client, Uri origin, string fingerprint, CancellationToken token)
    {
        var nonce = Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32));
        using var response = await client.PostAsync(new Uri(origin, DirectLmsConnect.DiscoveryPath + "?nonce=" + nonce), null, token);
        var proof = response.StatusCode == HttpStatusCode.OK ? await response.Content.ReadFromJsonAsync<DirectOffer>(token) : null;
        if (proof is null || !DirectLmsConnect.VerifyProof(proof, nonce, proof.Proof) ||
            !string.Equals(proof.Fingerprint, fingerprint, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("The SSH endpoint could not prove the registered LMS identity.");
    }

    internal Task<DirectOffer> DiscoverPublishedInstanceAsync(Guid hostId, string? pin, CancellationToken token) =>
        WithTunnelAsync(hostId, async (tunnel, reused) =>
        {
            using var control = httpClientFactory.CreateClient("direct-lms-control");
            using var probe = httpClientFactory.CreateClient("direct-lms-proof");
            return await DirectLmsConnect.VerifyEndpointAsync(control, new Uri(tunnel.ToConnection("/", reused).BaseUrl), probe, pin, token)
                ?? throw new InvalidOperationException("This server did not advertise a verified public LMS address.");
        }, token);

    internal async Task<RemoteLmsSshTunnelConnection> ConnectLanAsync(ManagedHost host, Uri destination,
        RemoteLmsSshTunnelConnection local, string path, ClaimsPrincipal user, string origin, LmsWebUiProbe web, CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(12));
        var ct = timeout.Token;
        try
        {
            await using var scope = scopeFactory.CreateAsyncScope();
            var services = scope.ServiceProvider;
            var config = services.GetRequiredService<IConfiguration>();
            if (!config.GetValue("DirectConnect:Enabled", true)) return local;
            var account = await BackgroundAccountLink.OperatorAsync(user, services, ct);
            if (account == null) return local with { LocalSignIn = "source" };
            var pinned = services.GetRequiredService<LmsAccountPairings>().Pin(host.Id, account.Id);
            var configured = config[$"DirectConnect:TrustedDestinations:{host.Id:N}"];
            if (configured != null && pinned != null && !configured.Equals(pinned, StringComparison.OrdinalIgnoreCase))
                throw new DirectAccessChoice(host.Name, "lanIdentity");
            var pin = configured ?? pinned;
            if (pin == null && !SshBrowserLaunch.Matches(account, host.Username))
                return local with { LocalSignIn = "account" };

            // Never reuse a forward that may still refer to an earlier address or saved login.
            var current = await LoadHostAsync(host.Id, ct);
            if (current == null || !SameSshLogin(host, current) || services.GetRequiredService<LmsManagementStore>().Enrolled(host.Id))
                throw new DirectAccessChoice(host.Name, "lanIdentity");
            using var tunnel = await OpenTunnelAsync(current, ct);
            if (tunnel.Login != host.Username) throw new DirectAccessChoice(host.Name, "lanIdentity");
            using var control = httpClientFactory.CreateClient("direct-lms-control");
            control.DefaultRequestHeaders.ConnectionClose = true;
            var endpoint = new Uri(tunnel.ToConnection("/", false).BaseUrl);
            var offer = await web.VerifyLanAsync(control, endpoint, destination, pin, ct);
            if (offer == null) return local with { LocalSignIn = "version" };

            // An explicit account selection takes precedence. A revoked mapping must never
            // silently fall through to the host's shared SSH credentials.
            if (pin != null)
            {
                var post = await services.GetRequiredService<DirectLmsConnect>().SignAsync(host.Id, offer, path, user, origin, ct);
                return await DirectLmsConnect.CanUseHandoffAsync(control, endpoint, offer.Host, origin, post, ct, offer.Challenge)
                    ? local with { DirectHandoff = post } : local with { LocalSignIn = "account" };
            }
            var ticket = await tunnel.RequestLaunchAsync(offer, path, origin, user, ct);
            return ticket == null ? local with { LocalSignIn = "permission" } : local with { SshLaunch = ticket };
        }
        catch (Exception ex) when (!token.IsCancellationRequested && ex is HttpRequestException or OperationCanceledException or
            JsonException or IOException or SocketException or Renci.SshNet.Common.SshException or InvalidOperationException)
        {
            logger.LogWarning("LAN sign-in for {HostId} failed with {Error}", host.Id, ex.GetType().Name);
            if (ex is InvalidOperationException) throw new DirectAccessChoice(host.Name, "lanIdentity");
            return local with { LocalSignIn = "connection" };
        }
    }

    internal static bool SameSshLogin(ManagedHost saved, ManagedHost current) =>
        saved.Id == current.Id && current.Kind == LinuxMadeSane.Core.Enums.ManagedHostKind.LmsHost &&
        saved.Hostname == current.Hostname && saved.Port == current.Port && saved.Username == current.Username &&
        saved.PrivateKeySecretReference == current.PrivateKeySecretReference &&
        saved.PrivateKeyPassphraseSecretReference == current.PrivateKeyPassphraseSecretReference &&
        saved.PasswordSecretReference == current.PasswordSecretReference &&
        saved.PrimaryAuthenticationType == current.PrimaryAuthenticationType && saved.FallbackAuthenticationType == current.FallbackAuthenticationType;

    private async Task<RemoteLmsSshTunnelConnection?> TryDirectAsync(RemoteLmsSshTunnel tunnel, string path, bool reused,
        ClaimsPrincipal? user, string? browserOrigin, CancellationToken token, string? registration, bool trustedSource, bool requestChoice)
    {
        RemoteLmsSshTunnelConnection? Choice(string host, string reason)
        {
            if (requestChoice) throw new DirectAccessChoice(host, reason);
            return null;
        }
        if (!DirectLmsConnect.SafePath(path)) return null;
        // A null result continues on this same tunnel without another browser request.
        string? verifiedHost = null;
        var connection = tunnel.ToConnection(path, reused);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(6));
        try
        {
            await using var scope = scopeFactory.CreateAsyncScope();
            var config = scope.ServiceProvider.GetRequiredService<IConfiguration>();
            if (!config.GetValue("DirectConnect:Enabled", true) || browserOrigin == null ||
                !browserOrigin.StartsWith("https://", StringComparison.Ordinal)) return null;
            var selectedPin = LmsAccountPairings.Account(user) is Guid account
                ? scope.ServiceProvider.GetRequiredService<LmsAccountPairings>().Pin(tunnel.Host.Id, account) : null;
            var configured = config[$"DirectConnect:TrustedDestinations:{tunnel.Host.Id:N}"];
            var machineHost = trustedSource ? PairedMachineAccess.Destination(config, tunnel.Host.Id, browserOrigin) : null;
            var machinePin = machineHost == null ? null : config[$"DirectConnect:MachineDestinations:{tunnel.Host.Id:N}:Fingerprint"];
            var pin = configured ?? selectedPin;
            if (machinePin != null && (registration != null && registration != machinePin || pin != null && pin != machinePin))
                throw new InvalidOperationException("The paired machine identity differs from the registered host.");
            if (pin != null && registration != null && !string.Equals(pin, registration, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("The registered and configured LMS identities differ.");
            using var control = httpClientFactory.CreateClient("direct-lms-control");
            using var probe = httpClientFactory.CreateClient("direct-lms-proof");
            var offer = await DirectLmsConnect.VerifyEndpointAsync(control, new Uri(connection.BaseUrl), probe,
                pin ?? registration ?? machinePin, timeout.Token);
            if (offer == null) return null;
            verifiedHost = offer.Host;
            var origin = new UriBuilder(Uri.UriSchemeHttps, offer.Host).Uri;
            if (machineHost != null)
            {
                if (offer.Host != machineHost || offer.Fingerprint != machinePin)
                    throw new InvalidOperationException("The published host does not match the machine pairing.");
                if (!offer.SupportsSshBrowserLaunch) return Choice(offer.Host, "unavailable");
                var grant = await tunnel.RequestLaunchAsync(offer, path, browserOrigin, user, timeout.Token,
                    scope.ServiceProvider.GetRequiredService<LocalInstanceIdentityService>());
                if (grant == null) return Choice(offer.Host, "review");
                var address = new Uri(origin, path).AbsoluteUri;
                return connection with { BaseUrl = origin.AbsoluteUri, LocalPort = 0, Url = address, TargetUrl = address, SshLaunch = grant };
            }
            if (pin == null && !await BackgroundAccountLink.TryLinkAsync(scope.ServiceProvider, tunnel.Host.Id,
                    offer, browserOrigin, user, tunnel.AccountLinkAsync, timeout.Token))
            {
                if (!offer.SupportsSshBrowserLaunch) return Choice(offer.Host, "pair");
                var launch = await tunnel.RequestLaunchAsync(offer, path, browserOrigin, user, timeout.Token);
                if (launch == null) return Choice(offer.Host, "pair");
                var target = new Uri(origin, path).AbsoluteUri;
                return connection with { BaseUrl = origin.AbsoluteUri, LocalPort = 0, Url = target, TargetUrl = target, SshLaunch = launch };
            }
            var handoff = await scope.ServiceProvider.GetRequiredService<DirectLmsConnect>()
                .SignAsync(tunnel.Host.Id, offer, path, user, browserOrigin, token);
            if (!await DirectLmsConnect.CanUseHandoffAsync(control, new Uri(connection.BaseUrl), offer.Host,
                    browserOrigin, handoff, timeout.Token, offer.Challenge)) return Choice(offer.Host, "review");
            var url = new Uri(origin, path).AbsoluteUri;
            return connection with { BaseUrl = origin.AbsoluteUri, LocalPort = 0, Url = url, TargetUrl = url, DirectHandoff = handoff };
        }
        catch (Exception ex) when (!token.IsCancellationRequested && ex is HttpRequestException or OperationCanceledException or JsonException)
        {
            logger.LogDebug("Direct LMS endpoint unavailable for {HostId}", tunnel.Host.Id);
            return verifiedHost == null ? null : Choice(verifiedHost, ex is OperationCanceledException ? "timeout" : "unavailable");
        }
    }

    private sealed class StaleRelayException(Exception inner) : InvalidOperationException(inner.Message, inner);

    private async Task<RemoteLmsSshTunnelConnection> BuildRelayConnectionAsync(
        RemoteLmsSshTunnel tunnel,
        string path,
        bool reused,
        CancellationToken cancellationToken,
        bool lanFallback = false)
    {
        var connection = tunnel.ToConnection(path, reused);
        using var client = httpClientFactory.CreateClient();
        try
        {
            await WaitForForwardedLmsReadyAsync(client, new Uri(new Uri(connection.BaseUrl), "/healthz"), cancellationToken);
        }
        catch (InvalidOperationException ex) when (reused && !cancellationToken.IsCancellationRequested)
        {
            throw new StaleRelayException(ex);
        }

        var relay = await relayCaddyService.PublishAsync(
            tunnel.Host,
            tunnel.LocalPort,
            path,
            cancellationToken, lanFallback);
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
        gates.Clear();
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

    private async Task<RemoteLmsSshTunnel> OpenTunnelAsync(ManagedHost host, CancellationToken token)
    {
        var credentials = await ResolveCredentialsAsync(host, token);
        var client = sshConnectionFactory.CreateSshClient(host, credentials, ConnectTimeout, KeepAliveInterval);
        try
        {
            await client.ConnectAsync(token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            if (!client.IsConnected)
                throw new InvalidOperationException("The SSH tunnel could not connect to the remote host.");
            return new RemoteLmsSshTunnel(host, client, StartForwardedPort(host, client));
        }
        catch
        {
            client.Dispose();
            throw;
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
        public string Login => client.ConnectionInfo.Username;

        public Task<string?> AccountLinkAsync(string json, CancellationToken token) =>
            AccountLinkSsh.SendOnConnectedChannelAsync(client, json, token);

        public Task<string?> RequestLaunchAsync(DirectOffer offer, string path, string origin, ClaimsPrincipal? user, CancellationToken token,
            LocalInstanceIdentityService? machine = null) =>
            SshBrowserLaunch.RequestAsync(client, offer, path, origin, user, token, machine);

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
    public string? SshLaunch { get; init; }
    public string? LocalSignIn { get; init; }
    public DirectPost? DirectHandoff { get; init; }
}

public sealed record RemoteLmsUpdateRequest(string Token);

public sealed record RemotePortalRegistrationRequest(string Token, string? Code);
public sealed record RemotePortalRegistrationStatus(Guid LocalInstanceId, Guid? OrganizationId, Guid? InstanceId, bool Registered, string Message);
