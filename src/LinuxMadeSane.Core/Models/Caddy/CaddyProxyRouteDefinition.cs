// Copyright (c) 2026 LMS Developer. All rights reserved.
// Applicable licence and release scope: see LICENSE.md for details.

using LinuxMadeSane.Core.Enums;

namespace LinuxMadeSane.Core.Models.Caddy;

public sealed record CaddyProxyRouteDefinition(
    Guid Id,
    string Name,
    string Hostname,
    string UpstreamUrl,
    string Description,
    bool EnableTls,
    DateTimeOffset CreatedAtUtc,
    DateTimeOffset UpdatedAtUtc,
    CaddyProxyRouteKind Kind = CaddyProxyRouteKind.HostnameReverseProxy,
    string SourceIp = "",
    int SourcePort = 0,
    string DestinationIp = "",
    int DestinationPort = 0,
    CaddyProxyTargetScheme DestinationScheme = CaddyProxyTargetScheme.Http,
    bool RewriteSecureCookiesForHttp = false,
    HybridKeyExchangePolicy KeyExchangePolicy = HybridKeyExchangePolicy.SystemDefault)
{
    [System.Text.Json.Serialization.JsonIgnore]
    public DateTimeOffset? ExpectedUpdatedAtUtc { get; init; }
}
