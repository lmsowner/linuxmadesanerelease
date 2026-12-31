// Copyright (c) 2026 LMS Developer. All rights reserved.
// Applicable licence and release scope: see LICENSE.md for details.

using System.ComponentModel.DataAnnotations;
using LinuxMadeSane.Core.Enums;

namespace LinuxMadeSane.Application.Contracts.Caddy;

public sealed class CaddyProxyRouteEditor
{
    public HybridKeyExchangePolicy KeyExchangePolicy { get; set; }
    public Guid? Id { get; set; }
    [System.Text.Json.Serialization.JsonIgnore] public DateTimeOffset? ExpectedUpdatedAtUtc { get; internal set; }

    public CaddyProxyRouteKind Kind { get; set; } = CaddyProxyRouteKind.HostnameReverseProxy;

    [Required]
    [StringLength(120)]
    public string Name { get; set; } = string.Empty;

    [StringLength(255)]
    public string Hostname { get; set; } = string.Empty;

    [StringLength(512)]
    public string UpstreamUrl { get; set; } = string.Empty;

    [StringLength(320)]
    public string Description { get; set; } = string.Empty;

    public bool EnableTls { get; set; } = true;

    [StringLength(512)]
    public string SourceIp { get; set; } = "127.0.0.1";

    [Range(1, 65535)]
    public int SourcePort { get; set; } = 8080;

    [StringLength(255)]
    public string DestinationIp { get; set; } = "127.0.0.1";

    [Range(1, 65535)]
    public int DestinationPort { get; set; } = 80;

    public CaddyProxyTargetScheme DestinationScheme { get; set; } = CaddyProxyTargetScheme.Http;

    public bool RewriteSecureCookiesForHttp { get; set; }
}
