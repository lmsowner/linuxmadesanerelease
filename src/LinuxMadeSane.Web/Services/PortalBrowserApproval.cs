// Copyright (c) 2026 LMS Developer. All rights reserved.
// Applicable licence and release scope: see LICENSE.md for details.

using LinuxMadeSane.Connect.Protocol.Models;
using LinuxMadeSane.Core.Abstractions;
using LinuxMadeSane.Core.Abstractions.Portal;
using LinuxMadeSane.Core.Security;

namespace LinuxMadeSane.Web.Services;

public sealed partial class RemoteLmsTunnelAccessService
{
    // All transitions, including cookie creation and policy changes, share portalGate.
    private bool strict;
    private HashSet<Guid> reviewers = [];
    private readonly Dictionary<Guid, Review> reviews = [];
    internal enum ReviewStatus { Requested, Approved, Active, Closed }
    internal sealed record Review(Guid Id, RemoteLmsPortalSessionRequest Request, Guid LocalInstance,
        string Origin, string? Registration, DateTimeOffset Deadline, DateTimeOffset SessionLimit,
        ReviewStatus Status = ReviewStatus.Requested, Guid? ApprovedBy = null, string? SessionHash = null);

    internal bool IsReviewer(Guid account)
    {
        if (PortalOperationGuard.Current is not null) return false;
        lock (portalGate) return strict && portalMinutes > 0 && reviewers.Contains(account);
    }

    private void PruneReviews(DateTimeOffset now)
    {
        foreach (var id in reviews.Where(x => x.Value.Status is ReviewStatus.Requested or ReviewStatus.Approved
            ? x.Value.Deadline <= now : x.Value.SessionLimit <= now).Select(x => x.Key).ToArray())
            reviews.Remove(id);
    }

    internal Review[] PendingReviews(Guid account)
    {
        lock (portalGate)
        {
            if (!IsReviewer(account)) return [];
            PruneReviews(DateTimeOffset.UtcNow);
            return reviews.Values.Where(x => x.Status != ReviewStatus.Closed).ToArray();
        }
    }

    internal bool Decide(Guid reviewer, Guid reviewId, bool approve)
    {
        RemoteLmsTunnelSession? revoked = null;
        lock (portalGate)
        {
            if (!IsReviewer(reviewer)) return false;
            PruneReviews(DateTimeOffset.UtcNow);
            var review = reviews.Values.SingleOrDefault(x => x.Id == reviewId);
            if (review == null || review.Status == ReviewStatus.Closed ||
                (approve && review.Status != ReviewStatus.Requested)) return false;
            if (!approve && review.SessionHash is { } hash)
                sessions.TryRemove(hash, out revoked);
            reviews[review.Request.SessionId] = review with
            {
                Status = approve ? ReviewStatus.Approved : ReviewStatus.Closed,
                ApprovedBy = approve ? reviewer : null, SessionHash = null
            };
        }
        revoked?.End();
        return true;
    }

    internal async Task<(int Status, RemoteLmsTunnelSessionIssueResult? Session)> OpenPortalBrowserAsync(
        HttpContext context, RemoteLmsPortalSessionRequest request)
    {
        const int denied = StatusCodes.Status403Forbidden;
        if (PortalOperationGuard.Current is not null) return (denied, null);
        bool needsApproval;
        lock (portalGate)
        {
            if (portalMinutes == 0) return (denied, null);
            needsApproval = strict;
        }
        if (!needsApproval)
        {
            var legacy = TryIssuePortalSession(request.UserEmail!, request.ExpiresAtUtc);
            return (legacy == null ? denied : StatusCodes.Status200OK, legacy);
        }

        // Only a versioned interactive request can enter local review. Maintenance,
        // scanning and old direct-access connectors cannot inherit this grant.
        var now = DateTimeOffset.UtcNow;
        if (request.Purpose != PortalBrowserSessionRequest.InteractivePurpose ||
            request.SessionId == Guid.Empty || request.SubjectId == Guid.Empty ||
            request.InstanceId == Guid.Empty || request.OrganisationId == Guid.Empty ||
            request.ExpiresAtUtc is not { } expiry || expiry <= now || expiry > now.AddHours(2) ||
            !System.Net.Mail.MailAddress.TryCreate(request.UserEmail, out var email) || email.Address != request.UserEmail)
            return (denied, null);

        var host = await context.RequestServices.GetRequiredService<IPortalConnectionStore>().GetAsync(context.RequestAborted);
        if (host is not { IsEnabled: true } || host.LocalInstanceId == Guid.Empty ||
            host.PortalOrganizationId != request.OrganisationId || host.PortalInstanceId != request.InstanceId ||
            string.IsNullOrWhiteSpace(host.PortalApiSecretReference) ||
            !Uri.TryCreate(host.PortalBaseUrl, UriKind.Absolute, out var origin) || origin.Scheme != Uri.UriSchemeHttps ||
            origin.UserInfo.Length != 0 || origin.AbsolutePath != "/" || origin.Query.Length != 0 || origin.Fragment.Length != 0)
            return (denied, null);

        CleanupExpired(now);
        Review current;
        lock (portalGate)
        {
            now = DateTimeOffset.UtcNow;
            if (!strict || portalMinutes == 0 || expiry <= now) return (denied, null);
            PruneReviews(now);
            if (!reviews.TryGetValue(request.SessionId, out var review))
            {
                if (reviews.Count >= 128) return (StatusCodes.Status429TooManyRequests, null);
                var limit = expiry < now.AddMinutes(portalMinutes) ? expiry : now.AddMinutes(portalMinutes);
                var deadline = limit < now.AddMinutes(3) ? limit : now.AddMinutes(3);
                reviews.Add(request.SessionId, new Review(Guid.NewGuid(), request, host.LocalInstanceId,
                    host.PortalBaseUrl, host.PortalApiKeyId, deadline, limit));
                return (StatusCodes.Status428PreconditionRequired, null);
            }
            if (review.Request != request || review.LocalInstance != host.LocalInstanceId || review.Origin != host.PortalBaseUrl ||
                review.Registration != host.PortalApiKeyId) return (denied, null);
            if (review.Status == ReviewStatus.Requested) return (StatusCodes.Status428PreconditionRequired, null);
            if (review.Status != ReviewStatus.Approved) return (denied, null);
            current = review;
        }

        if (current.ApprovedBy is not { } actor ||
            (await context.RequestServices.GetRequiredService<ISecurityUserStore>().GetAsync(actor, context.RequestAborted))?.IsEnabled != true)
            return (denied, null);

        lock (portalGate)
        {
            context.RequestAborted.ThrowIfCancellationRequested();
            if (!IsReviewer(actor) || current.Deadline <= DateTimeOffset.UtcNow ||
                !ReferenceEquals(current, reviews.GetValueOrDefault(request.SessionId))) return (denied, null);
            var issued = IssueLocked(email.Address, current.SessionLimit, current.Id);
            if (issued == null) return (denied, null);
            reviews[request.SessionId] = current with { Status = ReviewStatus.Active, SessionHash = HashToken(issued.SessionToken) };
            return (StatusCodes.Status200OK, issued);
        }
    }
}
