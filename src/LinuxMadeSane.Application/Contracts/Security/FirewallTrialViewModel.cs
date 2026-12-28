// Copyright (c) 2026 LMS Developer. All rights reserved.
// Applicable licence and release scope: see LICENSE.md for details.

namespace LinuxMadeSane.Application.Contracts.Security;

public sealed record FirewallTrialViewModel(
    Guid Id,
    string Title,
    string Detail,
    DateTimeOffset ExpiresAtUtc)
{
    public bool RequiresQuickCheck { get; init; }
}
