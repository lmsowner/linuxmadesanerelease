// Copyright (c) 2026 LMS Developer. See LICENSE.md.
namespace LinuxMadeSane.Application.Interfaces;

public interface IEdgeGatewayGuestLease
{
    Task<bool> MatchesAsync(Guid guest, string address, CancellationToken token);
}
