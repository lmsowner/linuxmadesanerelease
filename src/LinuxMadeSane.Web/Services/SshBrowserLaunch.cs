// Copyright (c) 2026 LMS Developer. All rights reserved.
// Applicable licence and release scope: see LICENSE.md for details.

// Copyright (c) 2026 LMS Developer. All rights reserved.
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using LinuxMadeSane.Application.Contracts.EdgeGateway;
using LinuxMadeSane.Application.Interfaces;
using LinuxMadeSane.Core.Abstractions;
using LinuxMadeSane.Core.Enums;
using LinuxMadeSane.Core.Models;
using LinuxMadeSane.Infrastructure.Services;
using Microsoft.AspNetCore.WebUtilities;
using Renci.SshNet;

namespace LinuxMadeSane.Web.Services;

// The administrator socket is reached through the authenticated SSH channel only.
// No browser account, issuer trust or host registration is written.
internal sealed record SshLaunchRequest(string Host, string Origin, string Path, string Challenge,
    string LinuxUser, bool SourceMfa, MachineProof? Machine = null);
internal sealed record SshLaunchTicket(Guid Account, SshLaunchRequest Request);

internal sealed class SshLaunchTickets(TimeProvider clock)
{
    private readonly Dictionary<string, (DateTimeOffset Until, SshLaunchTicket Ticket)> pending = new();
    private static string Hash(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    internal string Issue(SshLaunchTicket ticket)
    {
        var secret = WebEncoders.Base64UrlEncode(RandomNumberGenerator.GetBytes(32));
        lock (pending)
        {
            var now = clock.GetUtcNow();
            foreach (var key in pending.Where(x => x.Value.Until <= now).Select(x => x.Key).ToArray())
                pending.Remove(key);
            if (pending.Count >= 512) throw new InvalidOperationException("Too many pending browser launches.");
            pending.Add(Hash(secret), (now.AddSeconds(30), ticket));
        }
        return secret;
    }

    internal SshLaunchTicket? Take(string secret, string host, string origin)
    {
        lock (pending)
        {
            if (secret.Length != 43 || !pending.Remove(Hash(secret), out var item) || item.Until <= clock.GetUtcNow())
                return null;
            var req = item.Ticket.Request;
            return string.Equals(req.Host, host, StringComparison.OrdinalIgnoreCase) && req.Origin == origin
                ? item.Ticket : null;
        }
    }
}

internal static class SshBrowserLaunch
{
    internal static bool Allowed(EdgeGatewayAuthMode mode, bool mfa) => mode switch
    {
        EdgeGatewayAuthMode.PassThrough => true,
        EdgeGatewayAuthMode.RequireLogin or EdgeGatewayAuthMode.RequireMfa => mfa,
        _ => false
    };

    internal static bool Matches(SecurityUser? account, string login) =>
        !string.IsNullOrWhiteSpace(login) && account is { IsEnabled:true } &&
        account.LinuxUsername == login && (account.ManagedSshUsername ?? login) == login;

    internal static async Task<SecurityUser?> ResolveAsync(IServiceProvider services, SshLaunchRequest request, CancellationToken token)
    {
        var config = services.GetRequiredService<IConfiguration>();
        if (!config.GetValue("DirectConnect:Enabled", true) || !DirectLmsConnect.SafePath(request.Path) ||
            !Uri.TryCreate(request.Origin, UriKind.Absolute, out var source) || source.Scheme != "https" ||
            source.UserInfo.Length != 0 || source.GetLeftPart(UriPartial.Authority) != request.Origin)
            return null;
        if (LanBrowserConnect.IsAuthority(request.Host))
        {
            if (!request.SourceMfa || request.Machine != null) return null;
        }
        else
        {
            var routes = await services.GetRequiredService<IEdgeGatewayService>().ListRoutesAsync(token);
            var port = services.GetRequiredService<EdgeGatewayOptions>().LmsForwardAuthPort;
            var name = DirectLmsConnect.SelectHost(routes, port, config["DirectConnect:PreferredHostname"]);
            if (name == null || name != request.Host) return null;
            var route = routes.Single(r => r.Enabled && r.Hostname.Equals(name, StringComparison.OrdinalIgnoreCase));
            if (!Allowed(route.AuthMode, request.SourceMfa)) return null;
        }
        var user = await services.GetRequiredService<ISecurityUserStore>().FindByLinuxUsernameAsync(request.LinuxUser, token);
        return Matches(user, request.LinuxUser) ? user : null;
    }

    internal static async Task<IResult> IssueAsync(IServiceScopeFactory scopes, HttpContext context)
    {
        if (context.Connection.LocalIpAddress != null || context.Request.ContentLength is null or <= 0 or > 4096)
            return Results.BadRequest();
        var token = context.RequestAborted;
        var request = await context.Request.ReadFromJsonAsync<SshLaunchRequest>(token);
        if (request is not { Host.Length: > 0, Origin.Length: > 0, Path.Length: > 0, Challenge.Length: 43, LinuxUser.Length: > 0 })
            return Results.BadRequest();
        await using var scope = scopes.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var challenges = services.GetRequiredService<DirectLmsChallenges>();
        if (challenges.Find(request.Challenge, request.Host) == null) return Results.Conflict();
        if (request.Machine != null)
        {
            var machines = services.GetRequiredService<PairedMachineAccess>();
            var access = await machines.AuthorizeAsync(services, request, token);
            if (access == null || !challenges.Consume(request.Challenge, request.Host)) return Results.StatusCode(403);
            context.Response.Headers.CacheControl = "no-store";
            return Results.Text(services.GetRequiredService<SshLaunchTickets>().Issue(new(access.RouteId, request)));
        }
        var user = await ResolveAsync(services, request, token);
        if (user == null || !challenges.Consume(request.Challenge, request.Host)) return Results.StatusCode(403);
        context.Response.Headers.CacheControl = "no-store";
        return Results.Text(services.GetRequiredService<SshLaunchTickets>().Issue(new(user.Id, request)));
    }

    internal static async Task<string?> RequestAsync(SshClient client, DirectOffer offer, string path,
        string origin, ClaimsPrincipal? principal, CancellationToken token, LocalInstanceIdentityService? machine = null)
    {
        // A fixed command with no arguments derived from the browser. No prompts or sudo configuration changes.
        const string command = "/usr/bin/curl -q -fsS --max-time 5 --max-filesize 128 --noproxy localhost --unix-socket " +
            CloudflareTokenSshSender.SocketPath + " --json @- localhost/ssh-browser-launch";
        var login = client.ConnectionInfo.Username;
        var mfa = LmsAccountPairings.Account(principal) != null && long.TryParse(principal?.FindFirstValue("auth_time"), out var time)
            && time > 0 && time <= DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var request = new SshLaunchRequest(offer.Host, origin, path, offer.Challenge, login, mfa);
        if (machine != null)
            request = request with { Machine = await PairedMachineAccess.SignAsync(machine, request, token) };
        using var run = client.CreateCommand(login == "root" ? command : "sudo -n -- " + command);
        var execution = run.ExecuteAsync(token);
        await using (var input = run.CreateInputStream())
            await JsonSerializer.SerializeAsync(input, request,
                cancellationToken: token);
        await execution;
        var secret = run.Result.Trim();
        return run.ExitStatus == 0 && secret.Length == 43 && secret.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_')
            ? secret : null;
    }
}
