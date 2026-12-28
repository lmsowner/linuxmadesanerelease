// Copyright (c) 2026 LMS Developer. All rights reserved.
// Applicable licence and release scope: see LICENSE.md for details.

using LinuxMadeSane.Core.Models.EdgeGateway;

namespace LinuxMadeSane.Core.Abstractions;

public interface IEdgeGatewayCaddyManager
{
    Task<EdgeGatewayCaddyApplyResult> VerifyHybridOriginAsync(Uri origin, CancellationToken cancellationToken = default);
    Task<EdgeGatewayCaddyApplyResult> ApplyAsync(string caddyfile, CancellationToken cancellationToken = default);
    Task<EdgeGatewayCaddyApplyResult> RollbackAsync(CancellationToken cancellationToken = default);
    Task<EdgeGatewayCaddyApplyResult> ValidateAsync(string caddyfile, CancellationToken cancellationToken = default);
}
