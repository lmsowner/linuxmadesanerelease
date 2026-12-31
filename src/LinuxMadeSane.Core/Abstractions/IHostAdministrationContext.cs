// Copyright (c) 2026 LMS Developer. See LICENSE.md.
namespace LinuxMadeSane.Core.Abstractions;

// An enabled account, Guid.Empty for host-local administration, or null for
// a denied operation. This identity must never be used to unlock the vault.
public interface IHostAdministrationContext
{
    Task<Guid?> GetAdministratorIdAsync(CancellationToken token = default);
}
