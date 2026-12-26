// Copyright (c) 2026 LMS Developer. All rights reserved.
// Applicable licence and release scope: see LICENSE.md for details.

using LinuxMadeSane.Core.Enums;

namespace LinuxMadeSane.Core.Models;

public sealed record HostConnectionTestResult(
    ConnectionTestStatus Status,
    string Summary,
    string? Detail,
    DateTimeOffset CheckedAtUtc)
{
    public string? FailureLabel { get; init; }
}
