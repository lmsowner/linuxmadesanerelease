// Copyright (c) 2026 LMS Developer. All rights reserved.
// Applicable licence and release scope: see LICENSE.md for details.

namespace LinuxMadeSane.Infrastructure.Persistence.Entities;

public sealed class EdgeGatewayRouteEntity
{
    public Guid Id { get; set; }
    public Guid? VirtualMachineId { get; set; }
    public bool Enabled { get; set; }
    public string DisplayName { get; set; } = string.Empty;
    public string Hostname { get; set; } = string.Empty;
    public string DomainName { get; set; } = string.Empty;
    public int TargetScheme { get; set; }
    public string TargetHost { get; set; } = string.Empty;
    public int TargetPort { get; set; }
    public string TargetPathPrefix { get; set; } = string.Empty;
    public bool StripPathPrefix { get; set; } = true;
    public bool ForwardPathPrefix { get; set; }
    public int AuthMode { get; set; }
    public bool UsePublicHostHeader { get; set; }
    public string UpstreamSourceAddress { get; set; } = string.Empty;
    public bool StripForwardedFor { get; set; }
    public bool SkipUpstreamTlsVerification { get; set; }
    public string AllowedUsers { get; set; } = string.Empty;
    public string AllowedGroups { get; set; } = string.Empty;
    public bool AllowLanOnly { get; set; }
    public string AllowKnownIps { get; set; } = string.Empty;
    public string TemporaryIpApprovalRecipients { get; set; } = string.Empty;
    public string TemporaryIpApprovalAllowedCountryCodes { get; set; } = string.Empty;
    public bool TemporaryIpApprovalUseNotFoundResponse { get; set; }
    public int? TemporaryIpApprovalIdleTimeoutMinutes { get; set; }
    public int? TemporaryIpApprovalMaxLifetimeMinutes { get; set; }
    public string Notes { get; set; } = string.Empty;
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public int LastTestStatus { get; set; }
    public string LastTestMessage { get; set; } = string.Empty;
}
