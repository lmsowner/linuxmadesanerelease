// Copyright (c) 2026 LMS Developer. All rights reserved.
// Applicable licence and release scope: see LICENSE.md for details.

namespace LinuxMadeSane.Core.Models;

public sealed record TerminalConnectionRequest(
    string Username,
    string? Password,
    string? PrivateKey,
    string? PrivateKeyPassphrase,
    bool PreferStoredCredentials,
    int Columns,
    int Rows,
    string? WorkingDirectory = null,
    Guid? OwnerId = null)
{
    public Action<string>? Progress { get; init; }
    // Only interactive workspaces supply this server-resolved identity.
    public string? TmuxOwner { get; init; }
    public TmuxChoice? TmuxChoice { get; init; }
}

public sealed record TmuxChoice(Guid? ResumeId = null, bool PlainSsh = false);

public sealed record DetachedTmuxSession(Guid Id, DateTimeOffset StartedAtUtc, string Program, string Directory);

public sealed class TmuxChoiceRequiredException(
    string message, IReadOnlyList<DetachedTmuxSession> sessions, bool unavailable = false)
    : InvalidOperationException(message)
{
    public IReadOnlyList<DetachedTmuxSession> Sessions { get; } = sessions;
    public bool Unavailable { get; } = unavailable;
}
