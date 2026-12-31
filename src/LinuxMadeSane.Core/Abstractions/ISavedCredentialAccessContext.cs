// Copyright (c) 2026 LMS Developer. All rights reserved.
// Applicable licence and release scope: see LICENSE.md for details.
namespace LinuxMadeSane.Core.Abstractions;

public interface ISavedCredentialAccessContext
{
    // Host inventory and endpoint-bound forwards only. Never use this for general secret resolution.
    Task<Guid?> GetInventoryActorAsync(CancellationToken token = default) => GetAuthenticatedUserIdAsync(token);
    Task<bool> HasDirectLanAdminAsync(CancellationToken token = default) => Task.FromResult(false);

    // An enabled account ID, Guid.Empty for explicitly trusted host access, or null when denied.
    Task<Guid?> GetAuthenticatedUserIdAsync(CancellationToken token = default);
}
