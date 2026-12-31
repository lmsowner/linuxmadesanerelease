// Copyright (c) 2026 LMS Developer. All rights reserved.
// Applicable licence and release scope: see LICENSE.md for details.

using System.ComponentModel.DataAnnotations;
using LinuxMadeSane.Core.Enums;
using LinuxMadeSane.Core.Models;

namespace LinuxMadeSane.Application.Contracts;

public sealed class ManagedHostEditor : IValidatableObject
{
    public HybridKeyExchangePolicy KeyExchangePolicy { get; set; }
    public Guid? Id { get; set; }
    public Guid? BoundSshLoginId { get; set; }

    internal ManagedHostEditor WithLogin(SavedConnectionCredential login)
    {
        var copy = (ManagedHostEditor)MemberwiseClone();
        copy.BoundSshLoginId = null;
        copy.Password = login.Password;
        copy.PrivateKey = login.PrivateKey;
        copy.PrivateKeyPassphrase = login.Passphrase;
        copy.PrimaryAuthenticationType = login.Summary.Kind.SshAuthentication(login.Summary.HasPrivateKey);
        copy.FallbackAuthenticationType = null;
        copy.ClearStoredPassword = !login.Summary.HasPassword;
        copy.ClearStoredPrivateKey = !login.Summary.HasPrivateKey;
        copy.ClearStoredPrivateKeyPassphrase = !login.Summary.HasPassphrase;
        return copy;
    }

    [Required]
    public string Name { get; set; } = string.Empty;

    [Required]
    public string Hostname { get; set; } = string.Empty;

    [Range(1, 65535)]
    public int Port { get; set; } = 22;

    public string Environment { get; set; } = string.Empty;

    public string Description { get; set; } = string.Empty;

    [Required]
    public bool UseTmux { get; set; }
    public string DefaultWorkingDirectory { get; set; } = "/home";

    public HostOperatingStatus OperatingStatus { get; set; } = HostOperatingStatus.Unknown;

    public AuthenticationType PrimaryAuthenticationType { get; set; } = AuthenticationType.Password;

    public AuthenticationType? FallbackAuthenticationType { get; set; }

    public string Username { get; set; } = string.Empty;

    public string Password { get; set; } = string.Empty;

    public bool HasStoredPassword { get; set; }

    public bool ClearStoredPassword { get; set; }

    public string PrivateKey { get; set; } = string.Empty;

    public bool HasStoredPrivateKey { get; set; }

    public bool ClearStoredPrivateKey { get; set; }

    public string PrivateKeyPassphrase { get; set; } = string.Empty;

    public bool HasStoredPrivateKeyPassphrase { get; set; }

    public bool ClearStoredPrivateKeyPassphrase { get; set; }

    public bool UseKeyboardInteractiveFallback { get; set; }

    public string Platform { get; set; } = string.Empty;

    public ManagedHostKind HostKind { get; set; } = ManagedHostKind.SshHost;

    public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
    {
        if (string.IsNullOrWhiteSpace(Username) && (HostKind != ManagedHostKind.LmsHost || HasStoredPassword || HasStoredPrivateKey ||
            !string.IsNullOrWhiteSpace(Password) || !string.IsNullOrWhiteSpace(PrivateKey)))
            yield return new ValidationResult("Enter the SSH username for these credentials.", [nameof(Username)]);
    }
}
