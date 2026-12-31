// Copyright (c) 2026 LMS Developer. All rights reserved.
// Applicable licence and release scope: see LICENSE.md for details.

// Copyright (c) 2026 LMS Developer. All rights reserved.
using LinuxMadeSane.Core.Abstractions;
using LinuxMadeSane.Core.Enums;
using LinuxMadeSane.Core.Models.Ai;
using LinuxMadeSane.Core.Models;
using LinuxMadeSane.Infrastructure.Services;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Components.Authorization;

namespace LinuxMadeSane.Web.Services;

internal sealed class DirectAccessChoice(string? host, string reason) : Exception
{
    public string? Host { get; } = host;
    public string Reason { get; } = reason;
}

internal static class HostBrowserConnect
{
    internal const string ConnectTitle = "Connect locally using your verified account. If the host is unreachable, you can choose a temporary SSH relay.";
    internal static readonly TimeSpan Limit = TimeSpan.FromSeconds(75);

    // Opening inventory is separate from reading personal credentials or granting a target session.
    internal static bool CanLaunch(HttpContext context) =>
        !ManagementAccess.Delegated(context) && (ManagementAccess.Named(context.User) ||
            ManagementAccess.TrustedLan(context) || ManagementAccess.ExplicitSession(context));

    internal static bool MachineSource(HttpContext context) =>
        !ManagementAccess.Delegated(context) && ManagementAccess.TrustedLan(context) &&
        context.User.Identity?.IsAuthenticated != true && HttpMethods.IsPost(context.Request.Method) &&
        context.Request.IsHttps && context.Request.Headers.Origin.ToString() == $"https://{context.Request.Host}";

    internal static async Task<IResult> OpenAsync(HttpContext context, Guid hostId, IAntiforgery csrf,
        IManagedHostStore hosts, RemoteLmsSshTunnelService relay, LmsManagementStore management,
        LmsWebUiProbe web, ILoggerFactory logs)
    {
        context.Response.Headers.CacheControl = "no-store";
        context.Response.Headers["Referrer-Policy"] = "no-referrer";
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted);
        deadline.CancelAfter(Limit);
        var token = deadline.Token;
        try
        {
            if (!CanLaunch(context)) return Results.Unauthorized();
            await csrf.ValidateRequestAsync(context);
            var host = await hosts.GetAsync(hostId, token);
            if (host is null || host.Kind != ManagedHostKind.LmsHost) return Results.NotFound();
            var form = await context.Request.ReadFormAsync(token);
            var view = form["view"].ToString();
            var path = PathFor(view);
            if (AiLocalMachine.IsLocalMachine(hostId)) return Results.Json(new { url = path });
            var result = await ConnectAsync(context, host, path, management.Get(false, hostId)?.Registration,
                web, relay, form["connection"] == "relay", token).WaitAsync(token);
            return Results.Json(new { result.Url, result.DirectHandoff, result.SshLaunch, result.LocalSignIn });
        }
        catch (DirectAccessChoice choice) { return Results.Json(new { choice = choice.Reason, host = choice.Host }); }
        catch (AntiforgeryValidationException) { return Results.BadRequest(); }
        catch (UnauthorizedAccessException) { return Results.Unauthorized(); }
        catch (OperationCanceledException) { return Results.StatusCode(504); }
        catch (Exception ex)
        {
            logs.CreateLogger("LmsBrowserConnect").LogWarning("LMS launch for {HostId} failed with {Error}", hostId, ex.GetType().Name);
            return Results.StatusCode(502);
        }
    }

    internal static async Task<RemoteLmsSshTunnelConnection> ConnectAsync(HttpContext context, ManagedHost host,
        string path, ManagementRegistration? registration, LmsWebUiProbe web, RemoteLmsSshTunnelService relay,
        bool relayOnly, CancellationToken token)
    {
        if (!DirectLmsConnect.SafePath(path)) throw new InvalidOperationException("Invalid LMS path.");
        var hasSsh = !string.IsNullOrWhiteSpace(host.PrivateKeySecretReference) ||
                     !string.IsNullOrWhiteSpace(host.PasswordSecretReference);
        var name = LmsBrowserRoute.Hostname(host.Hostname);
        var external = await LmsBrowserRoute.IsExternalAsync(name, token);
        var registeredName = registration == null ? null : LmsManagementLinks.HttpsOrigin(registration.Origin).IdnHost;
        var privateRegistration = registeredName != null && (registeredName.Equals(name, StringComparison.OrdinalIgnoreCase)
            ? !external : !await LmsBrowserRoute.IsExternalAsync(registeredName, token));

        // A registered peer never hands credentials to a different LAN address.
        // For a saved SSH host, verify the native HTTPS listener over that same SSH login.
        if (!privateRegistration && (!external || (!hasSsh && registration == null)))
        {
            var status = await web.CheckAsync(host, token);
            if (status.AccessDenied) throw new DirectAccessChoice(name, "webDenied");
            if (status.Available && status.Origin is { } direct)
            {
                var url = new Uri(direct, path).AbsoluteUri;
                var local = new RemoteLmsSshTunnelConnection(host.Id, name, direct.AbsoluteUri, url, url, 0, false, DateTimeOffset.UtcNow);
                if (!external && registration == null && hasSsh && direct.Scheme == "https" &&
                    direct.IdnHost.Equals(name, StringComparison.OrdinalIgnoreCase) && LanBrowserConnect.IsAuthority(direct.Authority) &&
                    status.SignInPage?.AbsolutePath.Equals("/login", StringComparison.OrdinalIgnoreCase) == true &&
                    context.Request.IsHttps && context.Request.Headers.Origin.ToString() == $"https://{context.Request.Host}")
                    return await relay.ConnectLanAsync(host, direct, local, path, context.User,
                        $"https://{context.Request.Host}", web, token);
                return local;
            }
            if (!hasSsh) throw new DirectAccessChoice(name, "webUnavailable");
            if (!relayOnly) throw new DirectAccessChoice(name, "lanRelay");
            // A new POST must pass the LAN check again. Never silently publish a private host.
            return await relay.OpenLanFallbackAsync(host, registration, path, token);
        }

        var origin = $"{context.Request.Scheme}://{context.Request.Host}";
        try
        {
            var result = await relay.ConnectBrowserCoreAsync(host.Id, context.User, origin, path, hasSsh, token,
                trustedSource: MachineSource(context),
                requestChoice: true, relayOnly: relayOnly, localRegistration: privateRegistration ? registration : null);
            // Let a verified private peer apply its own network policy. No account handoff here.
            if (privateRegistration && ManagementAccess.TrustedLan(context) &&
                context.User.Identity?.IsAuthenticated != true && result.LocalSignIn == "source")
                return result with { LocalSignIn = null };
            return result;
        }
        catch (Exception error) when (privateRegistration && !external && hasSsh && TransportUnavailable(error, token))
        {
            // Only transport failures qualify. Denials, invalid proofs and revoked peers stay closed.
            if (!relayOnly) throw new DirectAccessChoice(name, "lanRelay");
            return await relay.OpenLanFallbackAsync(host, registration, path, token);
        }
    }

    internal static bool TransportUnavailable(Exception error, CancellationToken token) =>
        !token.IsCancellationRequested && error is OperationCanceledException or
            HttpRequestException { HttpRequestError: HttpRequestError.ConnectionError };

    // This flow can select a personal account, never grant SSH privileges or change device registration.
    internal static async Task<IResult> PairAsync(HttpContext context, Guid hostId, IAntiforgery csrf,
        IManagedHostStore hosts, HostAccountLinks links, IConfiguration config, ILoggerFactory logs)
    {
        context.Response.Headers.CacheControl = "no-store";
        context.Response.Headers["Referrer-Policy"] = "no-referrer";
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted);
        deadline.CancelAfter(TimeSpan.FromSeconds(45));
        var token = deadline.Token;
        try
        {
            if (!CanLaunch(context)) return Results.Unauthorized();
            await csrf.ValidateRequestAsync(context);
            var request = context.Request;
            var origin = $"https://{request.Host}";
            if (!request.IsHttps || request.Headers.Origin.ToString() != origin) return Results.StatusCode(403);
            if ((await hosts.GetAsync(hostId,token))?.Kind != ManagedHostKind.LmsHost) return Results.NotFound();
            var form = await request.ReadFormAsync(token);
            Guid? selected = null;
            if (form.ContainsKey("account"))
            {
                if (!Guid.TryParse(form["account"],out var account) || account == Guid.Empty) return Results.BadRequest();
                selected = account;
            }
            if (MachineSource(context) &&
                PairedMachineAccess.Destination(config,hostId,origin) != null)
                return Results.Json(new { step = "machine" });
            if (LmsAccountPairings.Account(context.User) == null) return Results.Json(new { step = "signin" });

            // Minimal endpoints run outside a Blazor circuit. Supply the validated request
            // principal to this request's credential context, which rechecks the enabled user.
            if (context.RequestServices.GetRequiredService<AuthenticationStateProvider>() is IHostEnvironmentAuthenticationStateProvider state)
                state.SetAuthenticationState(Task.FromResult(new AuthenticationState(context.User)));
            Guid? loginId = null;
            ManagedHostSshCredentials? login = null;
            if (form.TryGetValue("loginId", out var id))
            {
                if (!Guid.TryParse(id, out var parsed) || parsed == Guid.Empty || form.ContainsKey("sshUser")) return Results.BadRequest();
                loginId = parsed;
            }
            if (form.ContainsKey("sshUser"))
            {
                var username = form["sshUser"].ToString().Trim();
                var password = form["sshPassword"].ToString();
                var key = form["sshKey"].ToString();
                var passphrase = form["sshPassphrase"].ToString();
                if (username.Length is 0 or > 128 || username.Any(char.IsControl) ||
                    password.Length > 4096 || key.Length > 65536 || passphrase.Length > 4096 ||
                    (password.Length == 0) == (key.Length == 0) || (key.Length == 0 && passphrase.Length != 0))
                    return Results.Json(new { step = "loginError", message = "Enter a Linux username and a password or private key." });
                if (key.Length > 0)
                {
                    try { key = SshPrivateKeyText.Normalize(key) ?? throw new FormatException(); }
                    catch (FormatException) { return Results.Json(new { step = "loginError", message = "Enter a complete OpenSSH or PEM private key, including its BEGIN and END lines." }); }
                }
                login = new(username, password, key, passphrase);
            }
            var result = await links.RunAsync(hostId, context.User, origin, selected, token,
                loginId: loginId, suppliedLogin: login, chooseLogin: form["chooseLogin"] == "true");
            return selected.HasValue ? Results.Json(new { step = "saved" })
                : Results.Json(new { step = "accounts", result.Accounts, result.Selected });
        }
        catch (PersonalSshRequired ex) { return Results.Json(new { step = "login", options = ex.Options, message = ex.Message, failed = ex.Failed }); }
        catch (AntiforgeryValidationException) { return Results.BadRequest(); }
        catch (UnauthorizedAccessException) { return Results.Unauthorized(); }
        catch (OperationCanceledException) { return Results.StatusCode(504); }
        catch (Exception ex)
        {
            logs.CreateLogger("LmsBrowserConnect").LogWarning("Pairing check for {HostId} failed with {Error}",hostId,ex.GetType().Name);
            return Results.StatusCode(502);
        }
    }

    // Only a saved host and a known view cross the tab boundary. Grants stay in the destination window.
    internal static string Link(Guid id, string path = "/")
    {
        var view = path switch
        {
            "/" => "overview",
            "/ai/engine" => "ai",
            "/?tab=performance" => "performance",
            "/edge-gateway" => "gateway",
            "/edge-gateway?tab=caddy" => "caddy",
            _ => throw new ArgumentOutOfRangeException(nameof(path))
        };
        return $"/hosts/{id:D}/connect?view={view}";
    }

    internal static string PathFor(string view) => view switch
    {
        "overview" => "/",
        "ai" => "/ai/engine",
        "performance" => "/?tab=performance",
        "gateway" => "/edge-gateway",
        "caddy" => "/edge-gateway?tab=caddy",
        _ => throw new InvalidOperationException("Choose a supported LMS view.")
    };
}
