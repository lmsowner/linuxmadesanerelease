// Copyright (c) 2026 LMS Developer. All rights reserved.
// Applicable licence and release scope: see LICENSE.md for details.

namespace LinuxMadeSane.Core.Abstractions.Portal;

// The optional Portal connector validates a single launch against its registered
// Portal. Standalone accounts never call this interface.
public interface IWorkspaceFederation
{
    Task<WorkspaceLease?> RedeemAsync(string browserOrigin, string audience, string grant, CancellationToken token);
    Task<bool> ActiveAsync(Guid lease, Guid organisation, Guid machine, Guid subject, Guid resource, CancellationToken token);
}
public sealed record WorkspaceLease(Guid Id, Guid OrganizationId, Guid InstanceId, Guid SubjectId,
    Guid ResourceId, long Expires,long AuthenticatedAt = 0);

public interface IWorkspaceDesktopActivity
{
    IReadOnlyList<(Guid Login, Guid Resource)> ActiveWorkspaceLogins();
}
