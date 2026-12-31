// Copyright (c) 2026 LMS Developer. All rights reserved.
// Applicable licence and release scope: see LICENSE.md for details.

namespace LinuxMadeSane.Core.Security;

public enum PortalOperation
{
    TerminalSession, TerminalInput, TerminalCommand, StorageChange, AccountChange,
    TrustedNetworkChange, SecurityTrial, MessagingChange, TunnelDelegation, FileTransfer
}

public sealed class PortalOperationDeniedException(PortalOperation operation) : UnauthorizedAccessException(
    $"This approved Portal session cannot perform {operation}. Use a direct LMS session.")
{
    public PortalOperation Operation { get; } = operation;
}

// An additional restriction only. Absence of this marker never grants access.
// Flow through child scopes and async work, including singleton services. Channel-based
// workers do not inherit ExecutionContext, so check at admission before enqueueing.
public sealed class PortalOperationGuard(Guid reviewId, DateTimeOffset expires, CancellationToken ended)
{
    private static readonly AsyncLocal<PortalOperationGuard?> Ambient = new();
    public static PortalOperationGuard? Current => Ambient.Value;
    public Guid ReviewId { get; } = reviewId;

    public static void Demand(PortalOperation operation)
    {
        if (Current is not null) throw new PortalOperationDeniedException(operation);
    }

    public void CheckActive()
    {
        if (ended.IsCancellationRequested || expires <= DateTimeOffset.UtcNow)
            throw new UnauthorizedAccessException("The approved Portal session has ended.");
    }

    public async Task RunAsync(Func<Task> next)
    {
        CheckActive();
        var previous = Current;
        if (previous is not null && !ReferenceEquals(previous, this))
            throw new UnauthorizedAccessException("The Portal session changed.");
        Ambient.Value = this;
        try { await next(); }
        finally { Ambient.Value = previous; }
    }
}
