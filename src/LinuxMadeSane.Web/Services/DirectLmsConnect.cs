// Copyright (c) 2026 LMS Developer. All rights reserved.
// Applicable licence and release scope: see LICENSE.md for details.

using System.Net;
using System.Net.Sockets;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using LinuxMadeSane.Application.Contracts.EdgeGateway;
using LinuxMadeSane.Application.Interfaces;
using LinuxMadeSane.Core.Abstractions;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Caching.Memory;

namespace LinuxMadeSane.Web.Services;

public sealed record DirectOffer(string Host, string Challenge, string Proof, string PublicKey)
{
    public bool SupportsAccountPairing { get; init; }
    public bool SupportsSshBrowserLaunch { get; init; }
    public string? InstalledVersion { get; init; }
    public string? ReleaseChannel { get; init; }
    public string Fingerprint => Convert.ToHexString(SHA256.HashData(Convert.FromBase64String(PublicKey)));
}
public sealed record DirectAssertion(string Challenge, string Host, string Origin, Guid Subject, string Path, string Method, long AuthTime, long IssuedAt = 0)
{
    public Guid? RegistrationId { get; init; }
    public string? AccountName { get; init; }
    public string? RegistrationGeneration { get; init; }
}
public sealed record DirectPreflight(string Host, string Origin, DirectPost Post);
public sealed record DirectPost(string Payload, string PublicKey, string Signature);

// Per-process, short-lived challenges. Restarting the target invalidates outstanding handoffs.
public sealed class DirectLmsChallenges : IDisposable
{
    private readonly MemoryCache cache = new(new MemoryCacheOptions { SizeLimit = 1024 });
    // Signed peer checks must not evict browser handoff tickets or shorten replay protection.
    private readonly HashSet<(Guid Peer, string Nonce)> nonces = [];
    private readonly Queue<(long Time, (Guid Peer, string Nonce) Key)> expiry = new();
    private readonly object gate = new();
    public DirectOffer Issue(string host, string proof, string publicKey)
    {
        var offer = new DirectOffer(host, Random(), proof, publicKey);
        cache.Set(offer.Challenge, offer, new MemoryCacheEntryOptions().SetSize(1).SetAbsoluteExpiration(TimeSpan.FromSeconds(90)));
        return offer;
    }
    internal bool AcceptManagementNonce(Guid peer, string nonce)
    {
        lock (gate)
        {
            var now = Environment.TickCount64;
            while (expiry.TryPeek(out var oldest) && oldest.Time < now - 301000)
                nonces.Remove(expiry.Dequeue().Key);
            var key = (peer, nonce);
            if (nonces.Count >= 16384 || !nonces.Add(key)) return false;
            expiry.Enqueue((now, key));
            return true;
        }
    }
    private static string Random() => WebEncoders.Base64UrlEncode(RandomNumberGenerator.GetBytes(32));
    public DirectOffer? Find(string id, string host) =>
        id.Length == 43 && cache.TryGetValue<DirectOffer>(id, out var offer) &&
        string.Equals(offer?.Host, host, StringComparison.OrdinalIgnoreCase) ? offer : null;
    public bool IsProofRequest(string uri, string host) =>
        uri.StartsWith(DirectLmsConnect.ProofPath, StringComparison.Ordinal) &&
        Find(uri[DirectLmsConnect.ProofPath.Length..], host) != null;

    public bool Consume(string id, string host)
    {
        lock (gate)
        {
            if (Find(id, host) == null) return false;
            cache.Remove(id);
            return true;
        }
    }
    public void Dispose() => cache.Dispose();
}

public sealed class DirectLmsConnect(IConfiguration config, LocalInstanceIdentityService identity, ISecurityUserStore users, LmsAccountPairings pairings)
{
    public const string PublicPath = EdgeGatewayAuthenticationPaths.ApiPrefix + "/connect";
    public const string ProofPath = EdgeGatewayAuthenticationPaths.DirectConnectProofPrefix;
    public const string DiscoveryPath = "/internal/lms-tunnel/direct-connect";
    public const string PreflightPath = DiscoveryPath + "/preflight";
    private const string SignatureContext = "Linux Made Sane direct browser handoff v1\n";

    // Resolve once and connect to the checked address. A remote host cannot redirect the verifier into the local network.
    internal static HttpMessageHandler CreateProofHandler() => new SocketsHttpHandler
    {
        AllowAutoRedirect = false, UseCookies = false, UseProxy = false,
        ConnectCallback = async (ctx, token) =>
        {
            var addresses = await Dns.GetHostAddressesAsync(ctx.DnsEndPoint.Host, token);
            var allowed = addresses.Where(IsPublicAddress).ToArray();
            if (allowed.Length == 0) throw new HttpRequestException("No public address for this service.");
            var socket = new Socket(SocketType.Stream, ProtocolType.Tcp);
            try
            {
                await socket.ConnectAsync(allowed, ctx.DnsEndPoint.Port, token);
                return new NetworkStream(socket, ownsSocket: true);
            }
            catch { socket.Dispose(); throw; }
        }
    };

    internal static bool IsPublicAddress(IPAddress ip)
    {
        if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
        var b = ip.GetAddressBytes();
        if (b.Length == 16) return (b[0] & 0xe0) == 0x20 && !(b[0] == 0x20 && b[1] == 2) &&
            !(b[0] == 0x20 && b[1] == 1 && b[2] == 0);
        return b[0] is not (0 or 10 or 127) && b[0] < 224 &&
            !(b[0] == 169 && b[1] == 254) && !(b[0] == 192 && b[1] is 0 or 168) &&
            !(b[0] == 172 && b[1] is >= 16 and <= 31) && !(b[0] == 100 && b[1] is >= 64 and <= 127) &&
            !(b[0] == 198 && b[1] is 18 or 19);
    }

    internal static bool IsPublishedName(string? host) =>
        host is { Length: > 0 and <= 253 } && host.TrimEnd('.').Contains('.') &&
        Uri.CheckHostName(host) == UriHostNameType.Dns;

    internal static string? SelectHost(IEnumerable<EdgeGatewayRouteListItem> routes, int port, string? preferred)
    {
        // A browser account cookie is scoped to the whole hostname, including its other paths.
        var dedicated = routes.Where(r => r.Enabled).GroupBy(r => r.Hostname, StringComparer.OrdinalIgnoreCase)
            .Where(group => group.Count() == 1).Select(group => group.Single());
        var candidates = dedicated.Where(r => string.IsNullOrEmpty(r.TargetPathPrefix?.Trim('/')) &&
            Uri.TryCreate(r.TargetUrl, UriKind.Absolute, out var target) && target.IsLoopback && target.Port == port &&
            target.Scheme == "http" && target.PathAndQuery == "/" && target.UserInfo.Length == 0 &&
            IsPublishedName(r.Hostname)).ToArray();
        if (!string.IsNullOrWhiteSpace(preferred))
            return candidates.FirstOrDefault(r => r.Hostname.Equals(preferred.Trim(), StringComparison.OrdinalIgnoreCase))?.Hostname;
        var published = candidates.FirstOrDefault(r => r.DisplayName == $"LMS Server ({Environment.MachineName})");
        return published?.Hostname ?? candidates.OrderBy(r => r.Hostname, StringComparer.OrdinalIgnoreCase).FirstOrDefault()?.Hostname;
    }

    public async Task<DirectOffer?> DiscoverAsync(IEdgeGatewayService gateway, EdgeGatewayOptions options, DirectLmsChallenges challenges, string nonce, CancellationToken token, string? lanAuthority = null)
    {
        if (!config.GetValue("DirectConnect:Enabled", true)) return null;
        if (lanAuthority != null && !LanBrowserConnect.IsAuthority(lanAuthority)) return null;
        var host = lanAuthority ?? SelectHost(await gateway.ListRoutesAsync(token), options.LmsForwardAuthPort, config["DirectConnect:PreferredHostname"]);
        if (host == null) return null;
        var local = await identity.GetOrCreateAsync(token);
        var signature = await identity.SignAsync(local, ProofPayload(host, nonce), token);
        return challenges.Issue(host, Convert.ToBase64String(signature), local.PublicKey) with { SupportsSshBrowserLaunch = true };
    }

    internal static async Task<DirectOffer?> VerifyEndpointAsync(HttpClient control, Uri controlOrigin, HttpClient probe, string? pin, CancellationToken token, bool requireSshLaunch = false, Uri? lan = null)
    {
        if (lan != null && (lan.Scheme != "https" || lan.UserInfo.Length != 0 || !LanBrowserConnect.IsAuthority(lan.Authority))) return null;
        var nonce = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        var query = "?nonce=" + nonce + (lan == null ? "" : "&lan=" + Uri.EscapeDataString(lan.Authority));
        using var reply = await control.PostAsync(new Uri(controlOrigin, DiscoveryPath + query), null, token);
        if (!reply.IsSuccessStatusCode || reply.StatusCode == HttpStatusCode.NoContent) return null;
        var offer = await reply.Content.ReadFromJsonAsync<DirectOffer>(token);
        // Older peers can ignore the LAN parameter and offer a public route. Never follow it.
        if (offer == null || (lan == null ? !IsPublishedName(offer.Host) : offer.Host != lan.Authority) ||
            offer.Challenge?.Length != 43 || offer.Proof is not { Length: > 0 and < 256 }) return null;
        if (!VerifyProof(offer, nonce, offer.Proof))
            throw new InvalidOperationException("The remote LMS returned an invalid instance signature.");
        if (!string.IsNullOrWhiteSpace(pin) && !pin.Equals(offer.Fingerprint, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("The remote LMS identity differs from the paired instance.");
        if (requireSshLaunch && !offer.SupportsSshBrowserLaunch) return null;
        var origin = lan ?? new UriBuilder(Uri.UriSchemeHttps, offer.Host).Uri;
        using var response = await probe.GetAsync(new Uri(origin, ProofPath +
            Uri.EscapeDataString(offer.Challenge)), token);
        if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            throw new InvalidOperationException("The published LMS endpoint denied the connection check.");
        if (!response.IsSuccessStatusCode) return null;
        if (await response.Content.ReadAsStringAsync(token) != offer.Proof)
            throw new InvalidOperationException("The endpoint could not prove its LMS instance identity.");
        return offer;
    }

    internal static string ProofPayload(string host, string nonce) => $"LMS public endpoint proof v1\n{host}\n{nonce}";

    internal static bool VerifyProof(DirectOffer offer, string nonce, string received)
    {
        if (received != offer.Proof || offer.PublicKey is not { Length: > 0 and <= 256 }) return false;
        try
        {
            using var verifier = ECDsa.Create();
            var key = Convert.FromBase64String(offer.PublicKey);
            verifier.ImportSubjectPublicKeyInfo(key, out var read);
            return read == key.Length && verifier.VerifyData(Encoding.UTF8.GetBytes(ProofPayload(offer.Host, nonce)),
                Convert.FromBase64String(received), HashAlgorithmName.SHA256);
        }
        catch (Exception ex) when (ex is CryptographicException or FormatException or ArgumentException) { return false; }
    }

    internal static bool SafePath(string path)
    {
        if (path.Length is 0 or > 2048 || !path.StartsWith('/')) return false;
        var decoded = Uri.UnescapeDataString(path);
        return !decoded.StartsWith("//", StringComparison.Ordinal) && !decoded.Contains('\\') && !decoded.Any(char.IsControl);
    }

    public async Task<DirectPost?> SignAsync(Guid hostId, DirectOffer offer, string path, ClaimsPrincipal? principal, string? origin, CancellationToken token, ManagementRegistration? registration = null)
    {
        if (!config.GetValue("DirectConnect:Enabled", true) || principal?.Identity?.IsAuthenticated != true || origin == null || !origin.StartsWith("https://", StringComparison.Ordinal) ||
            !Guid.TryParse(principal.FindFirstValue(ClaimTypes.NameIdentifier), out var subject) ||
            !long.TryParse(principal.FindFirstValue("auth_time"), out var time) ||
            !principal.HasClaim("lms:mfa", "true") || !SafePath(path)) return null;
        var method = principal.FindFirstValue("amr");
        var account = await users.GetAsync(subject, token);
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        if (method is not ("passkey" or "otp") || account?.IsEnabled != true || time > now ||
            time <= now - 60L * LinuxMadeSane.Core.Models.SecuritySessionPolicy.NormalizeSessionLifetimeMinutes(account.SessionLifetimeMinutes)) return null;
        var configured = config[$"DirectConnect:TrustedDestinations:{hostId:N}"];
        var paired = pairings.Pin(hostId, subject);
        if (!string.Equals(configured ?? paired ?? registration?.Fingerprint, offer.Fingerprint, StringComparison.OrdinalIgnoreCase) ||
            registration != null && registration.Fingerprint != offer.Fingerprint ||
            configured != null && !Fresh(time)) return null;
        var issuer = await identity.GetOrCreateAsync(token);
        var payload = WebEncoders.Base64UrlEncode(JsonSerializer.SerializeToUtf8Bytes(
            new DirectAssertion(offer.Challenge, offer.Host, origin, subject, path, method, time, DateTimeOffset.UtcNow.ToUnixTimeSeconds())
            { RegistrationId = registration?.Id, RegistrationGeneration = registration?.Generation, AccountName = registration == null ? null : account.Email }));
        var signature = await identity.SignAsync(issuer, SignatureContext + payload, token);
        return new(payload, issuer.PublicKey, Convert.ToBase64String(signature));
    }

    public async Task<LinuxMadeSane.Core.Models.SecurityUser?> FindHandoffAccountAsync(Guid userId, string host,
        IEdgeGatewayService gateway, EdgeGatewayOptions options, CancellationToken token)
    {
        var account = await users.GetAsync(userId, token);
        if (account?.IsEnabled != true) return null;
        // LAN challenges include the port. The browser endpoint also checks the actual
        // listener and the caller's interface policy before accepting a local assertion.
        if (LanBrowserConnect.IsAuthority(host)) return account;
        var routes = await gateway.ListRoutesAsync(token);
        var selected = SelectHost(routes, options.LmsForwardAuthPort, host);
        var route = routes.FirstOrDefault(r => r.Enabled && r.Hostname.Equals(selected, StringComparison.OrdinalIgnoreCase));
        return route == null || route.AuthMode is LinuxMadeSane.Core.Enums.EdgeGatewayAuthMode.RequirePasskey or LinuxMadeSane.Core.Enums.EdgeGatewayAuthMode.Blocked
            ? null : account;
    }

    internal static async Task<bool> CanUseHandoffAsync(HttpClient control, Uri controlOrigin, string host,
        string? browserOrigin, DirectPost? handoff, CancellationToken token, string expectedChallenge)
    {
        if (handoff == null || browserOrigin == null) return false;
        using var reply = await control.PostAsJsonAsync(new Uri(controlOrigin, PreflightPath),
            new DirectPreflight(host, browserOrigin, handoff), token);
        if (reply.StatusCode != HttpStatusCode.OK) return false;
        var accepted = await reply.Content.ReadFromJsonAsync<JsonElement>(token);
        return accepted.ValueKind == JsonValueKind.Object && accepted.TryGetProperty("acceptedChallenge", out var challenge) &&
            challenge.ValueKind == JsonValueKind.String && challenge.GetString() == expectedChallenge;
    }

    internal static bool Fresh(long seconds)
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        return seconds <= now && seconds >= now - 300;
    }

    private static (string Fingerprint, DirectAssertion Assertion)? ReadSigned(DirectPost post, string host, string origin, IConfiguration config)
    {
        try
        {
            if (!config.GetValue("DirectConnect:Enabled", true)) return null;
            if (post.PublicKey.Length > 256 || post.Payload.Length > 5000 || post.Signature.Length > 128) return null;
            var key = Convert.FromBase64String(post.PublicKey);
            var fingerprint = Convert.ToHexString(SHA256.HashData(key));
            if (!origin.StartsWith("https://", StringComparison.Ordinal)) return null;
            using var verifier = ECDsa.Create();
            verifier.ImportSubjectPublicKeyInfo(key, out var read);
            if (read != key.Length || !verifier.VerifyData(Encoding.UTF8.GetBytes(SignatureContext + post.Payload),
                Convert.FromBase64String(post.Signature), HashAlgorithmName.SHA256)) return null;
            var assertion = JsonSerializer.Deserialize<DirectAssertion>(WebEncoders.Base64UrlDecode(post.Payload));
            if (assertion == null || assertion.Host != host || assertion.Origin != origin ||
                assertion.Method is not ("passkey" or "otp") ||
                string.IsNullOrEmpty(assertion.Path) || !SafePath(assertion.Path) || assertion.Challenge?.Length != 43) return null;
            return (fingerprint, assertion);
        }
        catch (Exception ex) when (ex is FormatException or CryptographicException or JsonException or ArgumentException) { return null; }
    }

    public static (Guid User, DirectAssertion Assertion)? Verify(DirectPost post, string host, string origin,
        IConfiguration config, LmsAccountPairings? pairings = null, LmsManagementStore? registrations = null)
    {
        if (ReadSigned(post, host, origin, config) is not { } signed) return null;
        var (fingerprint, assertion) = signed;
        if (assertion.RegistrationId is Guid reg && registrations?.MatchesIncoming(reg, assertion.RegistrationGeneration, fingerprint, host) != true) return null;
        var peer = config.GetSection($"DirectConnect:TrustedIssuers:{fingerprint}");
        if (peer.Exists())
        {
            if (origin != peer["Origin"] || !Fresh(assertion.AuthTime) ||
                !Guid.TryParse(peer[$"Users:{assertion.Subject:N}"], out var configured)) return null;
            return (configured, assertion);
        }
        var mapped = pairings?.Mapped(fingerprint, origin, assertion.Subject);
        if (mapped == null && assertion.RegistrationId is Guid registration)
            mapped = pairings?.MappedRegistration(registration, assertion.RegistrationGeneration!, fingerprint, origin, assertion.Subject);
        return mapped.HasValue && Fresh(assertion.IssuedAt) && assertion.AuthTime > 0 && assertion.AuthTime <= assertion.IssuedAt
            ? (mapped.Value, assertion) : null;
    }

    internal static (string Fingerprint, DirectAssertion Assertion)? CheckPairingRequest(DirectPost post,
        string host, string origin, IConfiguration config, LmsManagementStore registrations)
    {
        if (ReadSigned(post, host, origin, config) is not { } signed) return null;
        var a = signed.Assertion;
        return a.RegistrationId is Guid id && a.Subject != Guid.Empty && Fresh(a.IssuedAt) &&
            a.AuthTime > 0 && a.AuthTime <= a.IssuedAt && a.AccountName is {Length: > 0 and <= 254} &&
            !a.AccountName.Any(char.IsControl) && Uri.TryCreate(origin, UriKind.Absolute, out var uri) &&
            uri.Scheme == "https" && uri.UserInfo.Length == 0 && uri.GetLeftPart(UriPartial.Authority) == origin &&
            !config.GetSection($"DirectConnect:TrustedIssuers:{signed.Fingerprint}").Exists() &&
            registrations.MatchesIncoming(id, a.RegistrationGeneration, signed.Fingerprint, host) ? signed : null;
    }
}
