// Copyright (c) 2026 LMS Developer. All rights reserved.
// Applicable licence and release scope: see LICENSE.md for details.

// Copyright (c) 2026 LMS Developer. All rights reserved.
using System.Net.Http.Json;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using LinuxMadeSane.Core.Abstractions;
using LinuxMadeSane.Core.Enums;
using LinuxMadeSane.Core.Models;
using LinuxMadeSane.Application.Contracts.EdgeGateway;
using LinuxMadeSane.Application.Interfaces;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Caching.Memory;

namespace LinuxMadeSane.Web.Services;

public sealed record RegistrationInvitation(Guid Id, string Source, string Target, Guid User, string Account, string Fingerprint, string Challenge, SshRepairKey? SshKey = null);
public sealed record RegistrationExchange(Guid Id, string Source, string Verifier);
// The same canonical local path drives the consent label and the authenticated POST.
internal sealed record RepairLogin(Guid Id, string Source, string Account, string? SshUser = null)
{
    private const string Prefix = "/hosts/approve-registration/";
    internal string Path
    {
        get
        {
            var path = QueryHelpers.AddQueryString(QueryHelpers.AddQueryString(Prefix + Id, "source", Source), "account", Account);
            return SshUser == null ? path : QueryHelpers.AddQueryString(path, "sshUser", SshUser);
        }
    }

    internal static RepairLogin? Read(string? value)
    {
        if (value is null || value.Length > 2048 || !value.StartsWith(Prefix, StringComparison.Ordinal)) return null;
        var queryAt = value.IndexOf('?');
        if (queryAt < Prefix.Length || !Guid.TryParseExact(value[Prefix.Length..queryAt], "D", out var id)) return null;
        var query = QueryHelpers.ParseQuery(value[queryAt..]);
        if (!query.TryGetValue("source", out var sources) || !query.TryGetValue("account", out var accounts)) return null;
        var source = sources.ToString();
        var account = accounts.ToString();
        if (string.IsNullOrWhiteSpace(account) || account.Any(char.IsControl) ||
            !Uri.TryCreate(source, UriKind.Absolute, out var uri) || uri.Scheme != "https" ||
            uri.HostNameType != UriHostNameType.Dns || !uri.IsDefaultPort || uri.UserInfo.Length != 0 ||
            uri.GetLeftPart(UriPartial.Authority) != source) return null;
        var sshUser = query.TryGetValue("sshUser", out var names) ? names.ToString() : null;
        if (sshUser != null && (string.IsNullOrWhiteSpace(sshUser) || sshUser.Length > 128 || sshUser.Any(char.IsControl))) return null;
        var login = new RepairLogin(id, source, account, sshUser);
        return login.Path == value ? login : null;
    }

    internal bool ApprovedBy(HttpRequest request) =>
        HttpMethods.IsPost(request.Method) && request.IsHttps &&
        request.Headers.Origin.ToString() == $"https://{request.Host}" &&
        request.Query["approveRepair"].ToString() == Id.ToString();
}

internal sealed record RegistrationStart(RegistrationInvitation Invitation, string Verifier, Guid Host, string Hostname, int Port, ManagementRegistration? Previous);
internal sealed record RegistrationConsent(RegistrationInvitation Invitation, ManagementRegistration Registration, Guid Account, bool Redeemed = false, Guid? Trial = null);

// Only the initiating server holds the verifier. The browser carries a transaction ID.
public sealed class BrowserRegistrationState : IDisposable
{
    private readonly MemoryCache cache = new(new MemoryCacheOptions { SizeLimit = 512 });
    internal void Put<T>(string key, T value) where T : class =>
        cache.Set((typeof(T), key), value, new MemoryCacheEntryOptions().SetSize(1).SetAbsoluteExpiration(TimeSpan.FromMinutes(10)));
    internal T? Get<T>(string key) where T : class => cache.Get<T>((typeof(T), key));
    internal SemaphoreSlim ApprovalGate { get; } = new(1, 1);
    internal event Action<Guid>? HostChecked;
    internal void NotifyHostChecked(Guid host) => HostChecked?.Invoke(host);
    internal void Remove<T>(string key) where T : class => cache.Remove((typeof(T), key));
    internal void Finish(Guid id) => cache.Remove((typeof(RegistrationStart), id.ToString()));
    public void Dispose() => cache.Dispose();
}

public sealed class BrowserRegistration(BrowserRegistrationState state, LmsManagementStore store, LmsManagementLinks links,
    LocalInstanceIdentityService identity, LmsAccountPairings accounts, IHttpClientFactory clients, IManagedHostStore hosts, IEdgeGatewayService gateway,
    EdgeGatewayOptions options, IConfiguration config, IHostSshRepair ssh)
{
    internal const string Api = "/LMSMFAAuth/device-registration";
    internal static string Digest(string value) => WebEncoders.Base64UrlEncode(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
    private static string PublicOrigin(string value)
    {
        var uri = LmsManagementLinks.HttpsOrigin(value);
        if (!uri.IsDefaultPort || uri.HostNameType != UriHostNameType.Dns || !uri.Host.Contains('.'))
            throw new InvalidOperationException("Use the published HTTPS address for this LMS instance.");
        return uri.GetLeftPart(UriPartial.Authority);
    }
    internal async Task<string> PublishedAsync()
    {
        var name = DirectLmsConnect.SelectHost(await gateway.ListRoutesAsync(), options.LmsForwardAuthPort, config["DirectConnect:PreferredHostname"]);
        return name == null ? throw new InvalidOperationException("Publish an HTTPS address for this LMS instance first.") : PublicOrigin("https://" + name);
    }
    internal async Task<IResult> NavigateAsync(HttpContext context, Guid id, bool finish, RemoteLmsSshTunnelService tunnels)
    {
        context.Response.Headers.CacheControl = "no-store";
        context.Response.Headers["Referrer-Policy"] = "no-referrer";
        try
        {
            // A saved SSH connection can be checked locally. Browser registration needs
            // a published peer and a named account on each side.
            if (!finish && context.Request.Path.Value?.EndsWith("/repair-connection", StringComparison.OrdinalIgnoreCase) == true && !store.Enrolled(id))
                return Results.Redirect($"/hosts/{id}/management?repair=true");
            var origin = await PublishedAsync();
            var path = context.Request.Path.ToString();
            if (origin != $"{context.Request.Scheme}://{context.Request.Host}")
                return Results.Redirect(origin + path);
            if (SignedInAccount(context.User) == null)
                return Results.Redirect(QueryHelpers.AddQueryString(EdgeGatewayAuthenticationPaths.Login, "returnUrl", path));
            if (finish)
            {
                var target = Describe(id)?.Target ?? throw new InvalidOperationException("The repair request expired. Click Repair connection to try again.");
                await CompleteAsync(id, context.User);
                return Results.Redirect(target);
            }
            var address = store.Enrolled(id) ? null :
                new UriBuilder("https", (await tunnels.DiscoverPublishedInstanceAsync(id, null, context.RequestAborted)).Host)
                    .Uri.GetLeftPart(UriPartial.Authority);
            return Results.Redirect(await StartAsync(id, context.User, origin, address));
        }
        catch (Exception ex) when (ex is InvalidOperationException or HttpRequestException or TimeoutException or TaskCanceledException)
        {
            var message = ex is InvalidOperationException ? ex.Message : "The other LMS server could not be reached. Check its HTTPS address and try again.";
            return Results.Redirect(QueryHelpers.AddQueryString("/hosts/repair-error", "message", message));
        }
    }

    internal async Task<string> StartAsync(Guid host, ClaimsPrincipal actor, string origin, string? address)
    {
        var user = RepairAccount(actor);
        var item = await hosts.GetAsync(host);
        if (item == null || item.Kind != ManagedHostKind.LmsHost || ManagedHostCapabilities.Describe(item).IsLocalLmsHost)
            throw new InvalidOperationException("Choose a registered remote LMS host.");
        var previous = store.Get(false, host)?.Registration;
        if (origin != await PublishedAsync()) throw new InvalidOperationException("Open this action on the published LMS address.");
        var target = PublicOrigin(previous?.Origin ?? address ?? "");
        using var http = clients.CreateClient("direct-lms-proof");
        using var capability = await http.GetAsync(target + Api + "/available");
        if (!capability.IsSuccessStatusCode || await capability.Content.ReadAsStringAsync() != "lms-browser-registration-v1")
            throw new InvalidOperationException("Update LMS on the remote server to a version that supports browser re-registration.");
        var verifier = WebEncoders.Base64UrlEncode(RandomNumberGenerator.GetBytes(32));
        var invitation = new RegistrationInvitation(Guid.NewGuid(), origin, target, user, actor.FindFirstValue(ClaimTypes.Email) ?? actor.Identity?.Name ?? user.ToString(),
            (await identity.GetOrCreateAsync()).PublicKeyFingerprint, Digest(verifier));
        if (previous != null && capability.Headers.Contains("LMS-Repair-SSH") && capability.Headers.Contains("LMS-Repair-Login") &&
            (await ssh.CheckAsync(item, default)).FailureLabel == "Login rejected")
            invitation = invitation with { SshKey = await ssh.PrepareAsync(item, invitation, previous.Fingerprint, default) };
        state.Put(invitation.Id.ToString(), new RegistrationStart(invitation, verifier, host, item.Hostname, item.Port, previous));
        var path = capability.Headers.Contains("LMS-Repair-Login")
            ? new RepairLogin(invitation.Id, origin, invitation.Account, invitation.SshKey?.UserName).Path
            : QueryHelpers.AddQueryString("/hosts/approve-registration/" + invitation.Id, "source", origin);
        return target + QueryHelpers.AddQueryString(EdgeGatewayAuthenticationPaths.Login, "returnUrl", path);
    }
    internal RegistrationInvitation? Describe(Guid id) => state.Get<RegistrationStart>(id.ToString())?.Invitation;
    internal async Task<RegistrationInvitation> InspectAsync(Guid id, string source, string target, ClaimsPrincipal actor)
    {
        RepairAccount(actor);
        source = PublicOrigin(source);
        if (target != await PublishedAsync()) throw new InvalidOperationException("Use this server’s published LMS address.");
        using var http = clients.CreateClient("direct-lms-proof");
        http.MaxResponseContentBufferSize = 32768; // A signed repair request can include an OpenSSH public key.
        var invitation = await http.GetFromJsonAsync<RegistrationInvitation>(source + Api + "/request/" + id);
        if (invitation == null || invitation.Id != id || invitation.Source != source || invitation.Target != target ||
            invitation.User == Guid.Empty || invitation.Fingerprint?.Length != 64 || !invitation.Fingerprint.All(char.IsAsciiHexDigit) || invitation.Challenge?.Length != 43)
            throw new InvalidOperationException("The source did not confirm this re-registration request.");
        return invitation;
    }
    internal static Guid? SignedInAccount(ClaimsPrincipal actor)
    {
        if (actor.Identity?.IsAuthenticated == true && actor.HasClaim("lms:mfa", "true") &&
            actor.FindFirstValue("amr") == "email" &&
            Guid.TryParse(actor.FindFirstValue(ClaimTypes.NameIdentifier), out var account)) return account;
        return LmsAccountPairings.Account(actor);
    }

    private static Guid RepairAccount(ClaimsPrincipal actor) => SignedInAccount(actor)
        ?? throw new InvalidOperationException("Sign in to your LMS account to repair this connection.");

    internal async Task<string> ApproveLoginAsync(RepairLogin repair, HttpRequest request, ClaimsPrincipal actor)
    {
        if (!repair.ApprovedBy(request)) throw new InvalidOperationException("Open Repair connection from the host row and try again.");
        var invite = await InspectAsync(repair.Id, repair.Source, $"https://{request.Host}", actor);
        if (invite.Account != repair.Account || invite.SshKey?.UserName != repair.SshUser) throw new InvalidOperationException("The requesting account changed. Start the repair again.");
        return await AcceptAsync(invite, actor, approveSsh: repair.SshUser != null);
    }

    internal async Task<string> AcceptAsync(RegistrationInvitation invitation, ClaimsPrincipal actor, bool approveSsh = false)
    {
        var account = RepairAccount(actor);
        if (!long.TryParse(actor.FindFirstValue("auth_time"), out var authenticated) || !DirectLmsConnect.Fresh(authenticated))
            throw new InvalidOperationException("Sign in again on this server before approving re-registration.");
        var current = await InspectAsync(invitation.Id, invitation.Source, invitation.Target, actor);
        if (current != invitation) throw new InvalidOperationException("The request changed. Start re-registration again.");
        if (invitation.SshKey != null && !approveSsh)
            throw new InvalidOperationException("Use Repair connection to approve access for the displayed SSH account.");
        var key = invitation.Source + "/" + invitation.Id;
        await state.ApprovalGate.WaitAsync();
        try
        {
            var existing = state.Get<RegistrationConsent>(key);
            if (existing == null)
            {
                var registration = await links.CreateIncomingAsync(invitation.Target, new Uri(invitation.Source).Host, invitation.Fingerprint, default, unique: true);
                try
                {
                    Guid? trial = approveSsh ? await ssh.BeginAsync(invitation, account, default) : null;
                    state.Put(key, new RegistrationConsent(invitation, registration, account, Trial: trial));
                }
                catch
                {
                    store.Remove(true, registration.Id);
                    throw;
                }
            }
            else if (existing.Account != account || existing.Invitation != invitation)
                throw new InvalidOperationException("This repair was already approved for another account or request.");
        }
        finally { state.ApprovalGate.Release(); }
        return invitation.Source + "/hosts/finish-registration/" + invitation.Id;
    }

    internal async Task<ManagementRegistration?> RedeemAsync(RegistrationExchange request, bool cancel = false)
    {
        var key = request.Source + "/" + request.Id;
        await state.ApprovalGate.WaitAsync();
        try
        {
            var consent = state.Get<RegistrationConsent>(key);
            if (consent == null || request.Verifier?.Length != 43 ||
                !CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(Digest(request.Verifier)), Encoding.ASCII.GetBytes(consent.Invitation.Challenge)) ||
                store.Get(true, consent.Registration.Id) == null) return null;
            if (cancel)
            {
                if (consent.Redeemed) return null;
                if (consent.Trial is Guid pending) await ssh.RevertAsync(pending, default);
                store.Remove(true, consent.Registration.Id);
                return null;
            }
            if (!consent.Redeemed)
            {
                var invite = consent.Invitation;
                if (consent.Trial is Guid trial)
                {
                    try { await ssh.ConfirmAsync(trial, invite.SshKey!.PublicKey, default); }
                    catch (InvalidOperationException)
                    {
                        await ssh.RevertAsync(trial, default);
                        store.Remove(true, consent.Registration.Id);
                        throw;
                    }
                    consent = consent with { Trial = null };
                    state.Put(key, consent);
                }
                accounts.Link(new(invite.Source, invite.User, invite.Fingerprint, consent.Registration.Fingerprint,
                    DateTimeOffset.UtcNow.ToUnixTimeSeconds(), invite.Id), consent.Account);
                state.Put(key, consent with { Redeemed = true });
            }
            return consent.Registration;
        }
        finally { state.ApprovalGate.Release(); }
    }
    internal async Task<Guid> CompleteAsync(Guid id, ClaimsPrincipal actor)
    {
        var user = RepairAccount(actor);
        var start = state.Get<RegistrationStart>(id.ToString());
        if (start == null || start.Invitation.User != user) throw new InvalidOperationException("This re-registration request expired or belongs to another LMS account.");
        using var http = clients.CreateClient("direct-lms-proof");
        if (start.Invitation.SshKey != null) http.Timeout = TimeSpan.FromSeconds(30);
        var host = await hosts.GetAsync(start.Host) ?? throw new InvalidOperationException("The host was removed.");
        var exchange = new RegistrationExchange(id, start.Invitation.Source, start.Verifier);
        if (host.Hostname != start.Hostname || host.Port != start.Port || store.Get(false, host.Id)?.Registration != start.Previous)
            throw new InvalidOperationException("The host or its registration changed during repair. Start again from the host row.");
        var check = await ssh.CheckAsync(host, default, start.Invitation.SshKey);
        if (start.Invitation.SshKey is {} key && (check.Status != ConnectionTestStatus.Succeeded || host.Username != key.UserName))
        {
            using var cancelled = await http.PostAsJsonAsync(start.Invitation.Target + Api + "/cancel", exchange);
            throw new InvalidOperationException($"SSH verification failed for {host.Username}. The key change was not confirmed. {check.Summary}");
        }
        using var result = await http.PostAsJsonAsync(start.Invitation.Target + Api + "/redeem", exchange);
        if (result.StatusCode == System.Net.HttpStatusCode.Conflict)
            throw new InvalidOperationException("The destination could not verify the SSH key. Its login test will restore the previous settings.");
        result.EnsureSuccessStatusCode();
        var reg = await result.Content.ReadFromJsonAsync<ManagementRegistration>();
        if (reg?.Origin != start.Invitation.Target) throw new InvalidOperationException("The remote server did not approve this registration.");
        await links.VerifyAndSaveAsync(start.Host, host.Name, reg, user, default, start.Previous);
        accounts.PinApproved(start.Host, user, reg.Fingerprint);
        state.Finish(id);
        if (start.Invitation.SshKey != null) check = await ssh.CheckAsync(host, default);
        state.NotifyHostChecked(host.Id);
        if (check.Status != ConnectionTestStatus.Succeeded)
            throw new InvalidOperationException($"LMS management is connected. SSH as {host.Username} still needs attention. {check.Summary} {check.Detail}" +
                (check.FailureLabel == "Login rejected" && host.PrimaryAuthenticationType == AuthenticationType.PrivateKey
                    ? " Both instances need SSH repair support and an existing registration to restore the saved key." : ""));
        return start.Host;
    }
}
