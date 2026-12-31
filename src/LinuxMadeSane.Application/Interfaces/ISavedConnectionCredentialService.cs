// Copyright (c) 2026 LMS Developer. All rights reserved.
// Applicable licence and release scope: see LICENSE.md for details.

using LinuxMadeSane.Application.Contracts;
using LinuxMadeSane.Application.Contracts.Security;
namespace LinuxMadeSane.Application.Interfaces;

public interface ISavedConnectionCredentialService
{
    Task<IReadOnlyList<SavedConnectionCredentialSummary>> ListAsync(Guid userId, CancellationToken token = default);
    Task<SavedConnectionCredential?> ResolveAsync(Guid userId, Guid id, CancellationToken token = default);
    Task<SavedConnectionCredential> ResolveHostLoginAsync(Guid id, string server, int port, string username, CancellationToken token = default)
        => throw new NotSupportedException("This store cannot use a saved SSH host login.");
    Task<string> ResolveSmbPasswordAsync(Guid id, string server, string username, string domain, CancellationToken token = default)
        => throw new NotSupportedException("This store does not support saved SMB connections.");
    // Alternate stores must explicitly support scoped reads. Never fall back to resolving every secret.
    Task<SavedConnectionCredential> ResolveAsync(Guid userId, SshPortForward forward, bool metadataOnly, CancellationToken token = default)
        => throw new NotSupportedException("This store does not support scoped SSH forwards.");
    Task<SavedConnectionCredential> ResolveSmtpProviderAsync(Guid userId, Guid id, CancellationToken token = default)
        => throw new NotSupportedException("This store does not support scoped SMTP credentials.");
    Task<string> RevealSmtpClientPasswordAsync(Guid userId, string host, string username, CancellationToken token = default)
        => throw new NotSupportedException("This store does not support SMTP password disclosure.");
    Task<SavedConnectionCredentialSummary> SaveAsync(Guid userId, SavedConnectionCredentialEditor editor, CancellationToken token = default);
    Task<IReadOnlyList<SavedCredentialAudit>> AuditAsync(Guid userId, CancellationToken token = default);
    Task DeleteAsync(Guid userId, Guid id, CancellationToken token = default);
}
