// Copyright (c) 2026 LMS Developer. All rights reserved.
// Applicable licence and release scope: see LICENSE.md for details.

// Copyright (c) 2026 LMS Developer. All rights reserved.
using System.Security.Claims;
using System.Text.Json;
using LinuxMadeSane.Application.Interfaces;
using LinuxMadeSane.Core.Abstractions;
using LinuxMadeSane.Core.Enums;
using LinuxMadeSane.Core.Models;
using LinuxMadeSane.Infrastructure.Services;

namespace LinuxMadeSane.Web.Services;

public sealed record HostLoginAccount(Guid Id, string Email);
public sealed record HostAccountChoices(HostLoginAccount[] Accounts, Guid? Selected);
internal sealed record HostLinkOperation(string Request, Guid? Select, bool CreateOnly = false);

public sealed record PairingLoginOption(Guid Id, string Name, string Username);
internal sealed class PersonalSshRequired(string message, PairingLoginOption[] options, bool failed = false) : InvalidOperationException(message)
{
    public bool Failed { get; } = failed;
    public PairingLoginOption[] Options { get; } = options;
}

public sealed class HostAccountLinks(RemoteLmsSshTunnelService connections, IUserManagedHostCredentialProfileStore profiles,
    IUserManagedHostCredentialProfileService credentialsService, IManagedHostStore hosts, ISavedCredentialAccessContext access, LmsAccountPairings links, AccountLinkSsh ssh)
{
    public async Task<HostAccountChoices> RunAsync(Guid hostId, ClaimsPrincipal? principal, string origin,
        Guid? select, CancellationToken token, bool enableAccess = false,
        Guid? loginId = null, ManagedHostSshCredentials? suppliedLogin = null, bool chooseLogin = false)
    {
        var actor = LmsAccountPairings.Account(principal);
        if (!actor.HasValue || await access.GetAuthenticatedUserIdAsync(token) != actor)
            throw new InvalidOperationException("Sign in to this LMS with a passkey or authenticator first.");
        var host = await hosts.GetAsync(hostId, token);
        if (host?.Kind != ManagedHostKind.LmsHost || ManagedHostCapabilities.Describe(host).IsLocalLmsHost)
            throw new InvalidOperationException("Choose a registered remote LMS host.");
        async Task<PersonalSshRequired> ChooseAsync(string message, bool failed = false)
        {
            var available = await credentialsService.ListAsync(actor.Value, hostId, token);
            return new(message, available.Where(p => p.HasStoredPassword || p.HasStoredPrivateKey)
                .Select(p => new PairingLoginOption(p.Id, p.Name, p.Username)).ToArray(), failed);
        }

        if (chooseLogin) throw await ChooseAsync("Choose a saved SSH login or enter one for this pairing.");
        var credentials = suppliedLogin;
        if (credentials is null)
        {
            if (loginId is null)
            {
                // Keep the previous host-specific default. Using a central or ambiguous login requires a choice.
                var personal = await profiles.ListAsync(actor.Value, hostId, token);
                var matches = personal.Count == 1 ? personal : personal.Where(p => p.Username == host.Username).ToArray();
                if (matches.Count == 1) loginId = matches[0].Id;
            }
            var saved = loginId is Guid id ? await credentialsService.ResolveAsync(actor.Value, hostId, id, token) : null;
            if (saved is null || string.IsNullOrEmpty(saved.Password) && string.IsNullOrEmpty(saved.PrivateKey))
                throw await ChooseAsync("Choose a saved SSH login or enter one for this pairing.");
            credentials = new(saved.Username, saved.Password, saved.PrivateKey, saved.PrivateKeyPassphrase);
        }
        var request = await connections.DescribeAccountLinkAsync(hostId, principal, origin, token);
        if (enableAccess) await ssh.EnableAsync(host, credentials, token);
        string json;
        try { json = await ssh.SendAsync(host, credentials, JsonSerializer.Serialize(new HostLinkOperation(request.Encode(), select)), token); }
        catch (AccountLinkSshException ex) { throw await ChooseAsync(ex.Message, failed: true); }
        var reply = JsonSerializer.Deserialize<HostAccountChoices>(json, JsonSerializerOptions.Web) ?? throw new InvalidOperationException("No response from the destination.");
        if (select.HasValue)
        {
            if (reply.Selected != select) throw new InvalidOperationException("The account link was not saved.");
            links.Pin(hostId, actor.Value, request.Destination);
        }
        return reply;
    }

    // Registered only on the service's private administrator Unix socket.
    internal static async Task<IResult> ReceiveAsync(IServiceScopeFactory scopes, HttpContext context)
    {
        if (context.Connection.LocalIpAddress != null || context.Request.ContentLength is null or <= 0 or > 4096)
            return Results.BadRequest();
        var op = await context.Request.ReadFromJsonAsync<HostLinkOperation>(context.RequestAborted);
        if (LmsPairingRequest.Read(op?.Request) is not { } request) return Results.BadRequest();
        await using var scope = scopes.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var config = services.GetRequiredService<IConfiguration>();
        if (!config.GetValue("DirectConnect:Enabled", true)) return Results.StatusCode(403);
        var identity = await services.GetRequiredService<LocalInstanceIdentityService>().GetOrCreateAsync(context.RequestAborted);
        if (identity.PublicKeyFingerprint != request.Destination ||
            config.GetSection($"DirectConnect:TrustedIssuers:{request.Issuer}").Exists()) return Results.Conflict();
        var users = await services.GetRequiredService<ISecurityUserStore>().ListAsync(context.RequestAborted);
        var choices = users.Where(u => u.IsEnabled).OrderBy(u => u.Email).Select(u => new HostLoginAccount(u.Id, u.Email)).ToArray();
        var links = services.GetRequiredService<LmsAccountPairings>();
        if (op!.Select is Guid selected)
        {
            if (!choices.Any(u => u.Id == selected)) return Results.Conflict();
            if (op.CreateOnly)
            {
                try { links.LinkIfMissing(request, selected); }
                catch (InvalidOperationException) { return Results.Conflict(); }
            }
            else links.Link(request, selected);
            services.GetRequiredService<ILogger<HostAccountLinks>>().LogInformation("SSH administrator linked LMS issuer {Issuer} origin {Origin} subject {Subject} to account {Destination}", request.Issuer, request.Origin, request.Subject, selected);
        }
        return Results.Json(new HostAccountChoices(choices, links.Mapped(request.Issuer, request.Origin, request.Subject)));
    }
}
