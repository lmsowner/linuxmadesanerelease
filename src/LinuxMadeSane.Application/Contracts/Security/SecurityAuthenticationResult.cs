// Copyright (c) 2026 LMS Developer. All rights reserved.
// Applicable licence and release scope: see LICENSE.md for details.

using LinuxMadeSane.Core.Models;

namespace LinuxMadeSane.Application.Contracts.Security;

public sealed record SecurityAuthenticationResult(
    bool Succeeded,
    Guid? UserId,
    string? Email,
    int SessionLifetimeMinutes,
    string? FailureMessage)
{
    [System.Text.Json.Serialization.JsonIgnore]
    public long? VerifiedOtpStep { get; init; }
    public static SecurityAuthenticationResult Success(Guid userId, string email, int sessionLifetimeMinutes) =>
        new(true, userId, email, SecuritySessionPolicy.NormalizeSessionLifetimeMinutes(sessionLifetimeMinutes), null);

    public static SecurityAuthenticationResult Failure(string message) =>
        new(false, null, null, SecuritySessionPolicy.DefaultSessionLifetimeMinutes, message);
}
