// Copyright (c) 2026 LMS Developer. All rights reserved.
// Applicable licence and release scope: see LICENSE.md for details.

// Copyright (c) 2026 LMS Developer. All rights reserved.
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using LinuxMadeSane.Core.Abstractions;
using LinuxMadeSane.Core.Enums;
using LinuxMadeSane.Application.Contracts.EdgeGateway;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Caching.Memory;

namespace LinuxMadeSane.Web.Services;

// Explicit machine delegation, separate from personal sign-in and management registration.
internal sealed record MachineProof(string PublicKey, string Signature);
internal sealed record MachineAccess(string Issuer, string Origin, string Host, Guid RouteId);

internal sealed class PairedMachineAccess(IConfiguration config) : IDisposable
{
    private const string Cookie = "__Host-lms.machine";
    private readonly MemoryCache sessions = new(new MemoryCacheOptions { SizeLimit = 1024 });
    private static string Hash(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
    internal static string? Destination(IConfiguration settings, Guid hostId, string origin)
    {
        var peer = settings.GetSection($"DirectConnect:MachineDestinations:{hostId:N}");
        return settings.GetValue("DirectConnect:Enabled", true) && peer["Origin"] == origin &&
            peer["Fingerprint"] is { Length: 64 } fingerprint && fingerprint.All(char.IsAsciiHexDigit) &&
            Uri.CheckHostName(peer["Host"]) == UriHostNameType.Dns ? peer["Host"] : null;
    }

    private static string Payload(SshLaunchRequest request) => "LMS paired machine launch v1\n" +
        JsonSerializer.Serialize(new[] { request.Host, request.Origin, request.Path, request.Challenge, request.LinuxUser });

    internal static async Task<MachineProof> SignAsync(LocalInstanceIdentityService identity, SshLaunchRequest request, CancellationToken token)
    {
        var local = await identity.GetOrCreateAsync(token);
        var signature = await identity.SignAsync(local, Payload(request), token);
        return new(local.PublicKey, Convert.ToBase64String(signature));
    }

    internal static string? Verify(SshLaunchRequest request)
    {
        if (request.SourceMfa || request.Machine is not { PublicKey.Length: > 0 and <= 256, Signature.Length: > 0 and <= 128 } proof ||
            !DirectLmsConnect.SafePath(request.Path) || !Uri.TryCreate(request.Origin, UriKind.Absolute, out var origin) ||
            origin.Scheme != "https" || origin.UserInfo.Length != 0 || origin.GetLeftPart(UriPartial.Authority) != request.Origin)
            return null;
        try
        {
            var bytes = Convert.FromBase64String(proof.PublicKey);
            using var key = ECDsa.Create();
            key.ImportSubjectPublicKeyInfo(bytes, out var read);
            if (read != bytes.Length || key.KeySize != 256 || !key.VerifyData(Encoding.UTF8.GetBytes(Payload(request)),
                Convert.FromBase64String(proof.Signature), HashAlgorithmName.SHA256)) return null;
            return Convert.ToHexString(SHA256.HashData(bytes));
        }
        catch (Exception ex) when (ex is CryptographicException or FormatException or ArgumentException) { return null; }
    }

    private MachineAccess? Policy(string issuer, string origin, string host)
    {
        var peer = config.GetSection($"DirectConnect:MachinePeers:{issuer}");
        return config.GetValue("DirectConnect:Enabled", true) && peer["Origin"] == origin && peer["Host"] == host &&
            Guid.TryParse(peer["RouteId"], out var id) && id != Guid.Empty ? new(issuer, origin, host, id) : null;
    }

    internal async Task<MachineAccess?> AuthorizeAsync(IServiceProvider services, SshLaunchRequest request, CancellationToken token)
    {
        if (Verify(request) is not string issuer || Policy(issuer, request.Origin, request.Host) is not { } access) return null;
        var route = await services.GetRequiredService<IEdgeGatewayStore>().GetRouteAsync(access.RouteId, token);
        var port = services.GetRequiredService<EdgeGatewayOptions>().LmsForwardAuthPort;
        return route is { Enabled: true, TargetScheme: EdgeGatewayTargetScheme.Http, AuthMode: EdgeGatewayAuthMode.RequireMfa } &&
            route.Hostname == access.Host && route.TargetPort == port && string.IsNullOrEmpty(route.TargetPathPrefix) &&
            (route.TargetHost == "localhost" || route.TargetHost == "127.0.0.1" || route.TargetHost == "::1") &&
            string.IsNullOrWhiteSpace(route.AllowedUsers) && string.IsNullOrWhiteSpace(route.AllowedGroups) ? access : null;
    }

    internal void Start(HttpContext context, MachineAccess access)
    {
        var secret = WebEncoders.Base64UrlEncode(RandomNumberGenerator.GetBytes(32));
        var life = TimeSpan.FromMinutes(30);
        sessions.Set(Hash(secret), access, new MemoryCacheEntryOptions().SetSize(1).SetAbsoluteExpiration(life));
        context.Response.Cookies.Append(Cookie, secret, new CookieOptions
            { HttpOnly = true, Secure = true, Path = "/", MaxAge = life, SameSite = SameSiteMode.Lax, IsEssential = true });
    }

    internal MachineAccess? Read(HttpContext context)
    {
        if (!context.Request.IsHttps || context.Request.Host.Port is not (null or 443) ||
            context.Request.Cookies[Cookie] is not { Length: 43 } value ||
            !sessions.TryGetValue<MachineAccess>(Hash(value), out var access) || access == null ||
            context.Request.Host.Host != access.Host || Policy(access.Issuer, access.Origin, access.Host) != access)
            return null;
        return access;
    }

    internal void End(HttpContext context)
    {
        if (context.Request.Cookies[Cookie] is not { Length: 43 } value) return;
        sessions.Remove(Hash(value));
        context.Response.Cookies.Delete(Cookie, new CookieOptions { Secure = true, Path = "/" });
    }

    public void Dispose() => sessions.Dispose();
}
