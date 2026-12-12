// Copyright (c) 2026 LMS Developer. All rights reserved.
// Applicable licence and release scope: see LICENSE.md for details.

namespace LinuxMadeSane.Infrastructure.Persistence.Entities;

public sealed class InstallationAdministratorEntity
{
    public int Id { get; set; } = 1;
    public bool Retired { get; set; }
    public string Salt { get; set; } = "";
    public string CodeHash { get; set; } = "";
    public long CodeExpires { get; set; }
    public int Attempts { get; set; }
    public string? ProtectedTotp { get; set; }
    public long LastTotpStep { get; set; } = -1;
    public string? SessionId { get; set; }
    public long SessionExpires { get; set; }
}

// A privileged console install can issue temporary setup access even after the
// Installation Administrator has been retired. Its lifetime is independent.
public sealed class ConsoleSetupChallengeEntity
{
    public int Id { get; set; } = 1;
    public string CodeHash { get; set; } = "";
    public string Salt { get; set; } = "";
    public string? ProtectedSecret { get; set; }
    public long Expires { get; set; }
    public int Attempts { get; set; }
    public string? AuthorizationId { get; set; }
}
