// Copyright (c) 2026 LMS Developer. All rights reserved.
// Applicable licence and release scope: see LICENSE.md for details.

using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Primitives;
using LinuxMadeSane.Core.Security;

namespace LinuxMadeSane.Web.Services;

public sealed partial class RemoteLmsTunnelAccessService : IDisposable
{
    public const string CookieName = "lms.remote-tunnel";
    private static readonly TimeSpan GrantLifetime = TimeSpan.FromSeconds(90);
    private static readonly TimeSpan SessionLifetime = TimeSpan.FromHours(8);
    private readonly ConcurrentDictionary<string, RemoteLmsTunnelGrant> grants = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, RemoteLmsTunnelSession> sessions = new(StringComparer.Ordinal);

    private const int MaximumPortalMinutes = 120;
    private readonly object portalGate = new();
    private readonly IDisposable? policyChanges;
    private int portalMinutes = MaximumPortalMinutes;

    public RemoteLmsTunnelAccessService() { }

    public RemoteLmsTunnelAccessService(IConfiguration configuration)
    {
        void Refresh()
        {
            var enabled = configuration["RemoteAccess:PortalBrowserEnabled"];
            var duration = configuration["RemoteAccess:PortalBrowserSessionMinutes"];
            var minutes = MaximumPortalMinutes;
            if ((enabled != null && (!bool.TryParse(enabled, out var allow) || !allow)) ||
                (duration != null && (!int.TryParse(duration, out minutes) || minutes is < 1 or > MaximumPortalMinutes)))
                minutes = 0;
            var mode = configuration["RemoteAccess:PortalBrowserMode"] ?? "Legacy";
            var approvers = configuration.GetSection("RemoteAccess:PortalBrowserApproverUserIds").GetChildren()
                .Select(x => Guid.TryParse(x.Value, out var id) ? id : Guid.Empty).ToHashSet();
            if (mode is not ("Legacy" or "RequireLocalApproval") ||
                (mode == "RequireLocalApproval" && (approvers.Count == 0 || approvers.Contains(Guid.Empty))))
                minutes = 0;
            ApplyPortalLimit(minutes, mode == "RequireLocalApproval", approvers);
        }
        policyChanges = ChangeToken.OnChange(configuration.GetReloadToken, Refresh);
        Refresh();
    }

    private void ApplyPortalLimit(int minutes, bool requireApproval, HashSet<Guid> approvers)
    {
        List<RemoteLmsTunnelSession> revoked = [];
        lock (portalGate)
        {
            var previous = portalMinutes;
            var changed = requireApproval != strict || (requireApproval && !reviewers.SetEquals(approvers));
            strict = requireApproval;
            reviewers = approvers;
            portalMinutes = minutes;
            if (!changed && minutes >= previous) return;
            reviews.Clear();
            // A tightened local policy requires a fresh Portal session. SSH grants are independent.
            foreach (var (key, session) in sessions)
                if (session.PortalUserEmail != null && sessions.TryRemove(key, out var removed))
                    revoked.Add(removed);
        }
        foreach (var session in revoked) session.End();
    }

    public void Dispose()
    {
        policyChanges?.Dispose();
        ApplyPortalLimit(0, false, []);
    }

    public RemoteLmsTunnelGrantIssueResult IssueGrant(string? requestedPath)
    {
        PortalOperationGuard.Demand(PortalOperation.TunnelDelegation);
        CleanupExpired(DateTimeOffset.UtcNow);

        var token = CreateToken();
        var tokenHash = HashToken(token);
        var now = DateTimeOffset.UtcNow;
        var expiresAtUtc = now.Add(GrantLifetime);
        grants[tokenHash] = new RemoteLmsTunnelGrant(
            NormalizeReturnUrl(requestedPath),
            expiresAtUtc);

        return new RemoteLmsTunnelGrantIssueResult(token, expiresAtUtc);
    }

    public RemoteLmsTunnelSessionIssueResult? ConsumeGrant(string? token)
    {
        PortalOperationGuard.Demand(PortalOperation.TunnelDelegation);
        if (string.IsNullOrWhiteSpace(token))
        {
            return null;
        }

        CleanupExpired(DateTimeOffset.UtcNow);

        var tokenHash = HashToken(token.Trim());
        if (!grants.TryRemove(tokenHash, out var grant) ||
            grant.ExpiresAtUtc <= DateTimeOffset.UtcNow)
        {
            return null;
        }

        var sessionToken = CreateToken();
        var sessionTokenHash = HashToken(sessionToken);
        var expiresAtUtc = DateTimeOffset.UtcNow.Add(SessionLifetime);
        sessions[sessionTokenHash] = new RemoteLmsTunnelSession(expiresAtUtc);

        return new RemoteLmsTunnelSessionIssueResult(
            sessionToken,
            grant.ReturnUrl,
            expiresAtUtc);
    }

    private RemoteLmsTunnelSession? FindSession(IPAddress? address, string? token)
    {
        if (address is null || !IPAddress.IsLoopback(address) || string.IsNullOrWhiteSpace(token)) return null;
        return sessions.TryGetValue(HashToken(token.Trim()), out var session) &&
               session.ExpiresAtUtc > DateTimeOffset.UtcNow && !session.Ended.IsCancellationRequested ? session : null;
    }

    // A valid independent SSH or legacy session has no extra operation restriction.
    // An invalid cookie is a different result and must not be treated as direct access.
    internal bool TryResolveTunnel(IPAddress? address, string? token, out PortalOperationGuard? guard)
    {
        var session = FindSession(address, token);
        guard = session?.Guard;
        return session is not null;
    }

    internal PortalOperationGuard? Restriction(IPAddress? address, string? token) =>
        FindSession(address, token)?.Guard;

    public bool IsAuthorized(IPAddress? remoteIpAddress, string? sessionToken) =>
        FindSession(remoteIpAddress, sessionToken) != null;

    // The HTTP request can be a long-running Blazor circuit or WebSocket.
    internal bool TryAuthorizeRequest(HttpContext context, out CancellationTokenRegistration registration)
    {
        registration = default;
        var session = FindSession(context.Connection.RemoteIpAddress, context.Request.Cookies[CookieName]);
        if (session is null) return false;
        // Do not grant an approved tunnel outside its operation policy, even if
        // a future pipeline edit accidentally omits the restriction middleware.
        if (session.Guard is not null && !ReferenceEquals(PortalOperationGuard.Current, session.Guard))
            throw new UnauthorizedAccessException("Missing approved Portal session restrictions.");
        registration = session.Ended.UnsafeRegister(static state => ((HttpContext)state!).Abort(), context);
        return !session.Ended.IsCancellationRequested;
    }

    // Email is reporting metadata, never a named LMS account or an authorisation claim.
    public RemoteLmsTunnelSessionIssueResult IssuePortalSession(string userEmail) =>
        TryIssuePortalSession(userEmail, null) ?? throw new UnauthorizedAccessException("Portal browser access is unavailable.");

    internal RemoteLmsTunnelSessionIssueResult? TryIssuePortalSession(string userEmail, DateTimeOffset? requestedExpiry)
    {
        if (string.IsNullOrWhiteSpace(userEmail) || userEmail.Length > 254 ||
            !System.Net.Mail.MailAddress.TryCreate(userEmail, out _)) return null;

        CleanupExpired(DateTimeOffset.UtcNow);
        lock (portalGate)
        {
            return strict ? null : IssueLocked(userEmail, requestedExpiry);
        }
    }

    private RemoteLmsTunnelSessionIssueResult? IssueLocked(string userEmail, DateTimeOffset? requestedExpiry, Guid? reviewId = null)
    {
        var now = DateTimeOffset.UtcNow;
        if (portalMinutes == 0 || requestedExpiry <= now) return null;
        var expiry = now.AddMinutes(portalMinutes);
        if (requestedExpiry is { } earlier && earlier < expiry) expiry = earlier;
        var token = CreateToken();
        sessions[HashToken(token)] = new RemoteLmsTunnelSession(expiry, userEmail.Trim(), new CancellationTokenSource(expiry - now), reviewId);
        return new RemoteLmsTunnelSessionIssueResult(token, "/", expiry);
    }

    public string? GetPortalUserEmail(IPAddress? remoteAddress, string? token) =>
        FindSession(remoteAddress, token)?.PortalUserEmail;

    internal bool AuthorizeUpdate(IPAddress? remoteAddress, string host, string? token)
    {
        if (remoteAddress is null || !IPAddress.IsLoopback(remoteAddress.IsIPv4MappedToIPv6 ? remoteAddress.MapToIPv4() : remoteAddress)) return false;
        if (!host.Equals("localhost", StringComparison.OrdinalIgnoreCase) &&
            (!IPAddress.TryParse(host.Trim('[', ']'), out var address) || !IPAddress.IsLoopback(address))) return false;
        return ConsumeGrant(token) is not null;
    }

    public static string NormalizeReturnUrl(string? returnUrl)
    {
        if (string.IsNullOrWhiteSpace(returnUrl))
        {
            return "/";
        }

        var trimmed = returnUrl.Trim();
        return trimmed.StartsWith("/", StringComparison.Ordinal) &&
               !trimmed.StartsWith("//", StringComparison.Ordinal) &&
               !trimmed.StartsWith("/\\", StringComparison.Ordinal)
            ? trimmed
            : "/";
    }

    private void CleanupExpired(DateTimeOffset now)
    {
        foreach (var (key, value) in grants)
        {
            if (value.ExpiresAtUtc <= now)
            {
                grants.TryRemove(key, out _);
            }
        }

        foreach (var (key, value) in sessions)
        {
            if (value.ExpiresAtUtc <= now)
            {
                if (sessions.TryRemove(key, out var removed)) removed.End();
            }
        }
    }

    private static string CreateToken()
    {
        Span<byte> bytes = stackalloc byte[32];
        RandomNumberGenerator.Fill(bytes);
        return Convert.ToBase64String(bytes)
            .TrimEnd('=')
            .Replace('+', '-')
            .Replace('/', '_');
    }

    private static string HashToken(string token)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(token));
        return Convert.ToHexString(bytes);
    }

    private sealed record RemoteLmsTunnelGrant(
        string ReturnUrl,
        DateTimeOffset ExpiresAtUtc);

    private sealed record RemoteLmsTunnelSession(DateTimeOffset ExpiresAtUtc, string? PortalUserEmail = null,
        CancellationTokenSource? Lifetime = null, Guid? ReviewId = null)
    {
        public PortalOperationGuard? Guard { get; } = ReviewId is { } id
            ? new PortalOperationGuard(id, ExpiresAtUtc, Lifetime!.Token) : null;
        public CancellationToken Ended { get; } = Lifetime?.Token ?? default;
        public void End()
        {
            Lifetime?.Cancel();
            Lifetime?.Dispose();
        }
    }
}

public sealed record RemoteLmsTunnelGrantIssueResult(
    string Token,
    DateTimeOffset ExpiresAtUtc);

public sealed record RemoteLmsTunnelSessionIssueResult(
    string SessionToken,
    string ReturnUrl,
    DateTimeOffset ExpiresAtUtc);

public sealed record RemoteLmsPortalSessionRequest(string? UserEmail)
{
    public DateTimeOffset? ExpiresAtUtc { get; init; }
    public Guid SessionId { get; init; }
    public Guid SubjectId { get; init; }
    public Guid OrganisationId { get; init; }
    public Guid InstanceId { get; init; }
    public string? Purpose { get; init; }
}
