// Copyright (c) 2026 LMS Developer. All rights reserved.
// Applicable licence and release scope: see LICENSE.md for details.

using LinuxMadeSane.Core.Enums;

namespace LinuxMadeSane.Core.Models;

public sealed record ManagedHost(
    Guid Id,
    string Name,
    string Hostname,
    int Port,
    string Environment,
    string Description,
    string DefaultWorkingDirectory,
    HostOperatingStatus OperatingStatus,
    AuthenticationType PrimaryAuthenticationType,
    AuthenticationType? FallbackAuthenticationType,
    string Username,
    string? PasswordSecretReference,
    string? PrivateKeySecretReference,
    string? PrivateKeyPassphraseSecretReference,
    bool UseKeyboardInteractiveFallback,
    DateTimeOffset? LastSeenUtc,
    ConnectionTestStatus LastConnectionTestStatus,
    string Platform,
    ManagedHostKind Kind = ManagedHostKind.SshHost,
    HybridKeyExchangePolicy KeyExchangePolicy = HybridKeyExchangePolicy.SystemDefault,
    bool UseTmux = false);
