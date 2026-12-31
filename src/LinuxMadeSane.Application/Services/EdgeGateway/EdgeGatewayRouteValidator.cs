// Copyright (c) 2026 LMS Developer. All rights reserved.
// Applicable licence and release scope: see LICENSE.md for details.

using System.Net;
using System.Text.RegularExpressions;
using LinuxMadeSane.Core.Enums;
using LinuxMadeSane.Core.Models.EdgeGateway;
using LinuxMadeSane.Application.Services;

namespace LinuxMadeSane.Application.Services.EdgeGateway;

public static partial class EdgeGatewayRouteValidator
{
    public static string NormalizeHostname(string value)
    {
        var normalized = StripScheme(value).Trim().TrimEnd('.').ToLowerInvariant();
        if (!IsValidHostname(normalized))
        {
            throw new InvalidOperationException("Enter a valid hostname such as nas.example.com.");
        }

        return normalized;
    }

    public static string NormalizeDomainName(string value)
    {
        var normalized = NormalizeHostname(value);
        if (normalized.Count(static character => character == '.') < 1)
        {
            throw new InvalidOperationException("Enter a real public domain such as example.com.");
        }

        return normalized;
    }

    public static bool IsPrivateWebAddress(IPAddress ip)
    {
        if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
        var bytes = ip.GetAddressBytes();
        if (IPAddress.IsLoopback(ip)) return true;
        return bytes.Length == 16 ? ip.IsIPv6UniqueLocal && ip.ScopeId == 0 :
            bytes[0] == 10 || (bytes[0] == 192 && bytes[1] == 168) ||
            (bytes[0] == 172 && bytes[1] is >= 16 and <= 31) || (bytes[0] == 100 && bytes[1] is >= 64 and <= 127);
    }

    public static void ValidateWorkspaceIsolation(IReadOnlyList<EdgeGatewayRoute> routes, int lmsPort)
    {
        foreach (var app in routes.Where(r => r.Enabled && r.AuthMode == EdgeGatewayAuthMode.ApplicationWorkspace))
        {
            if (app.TargetPort == lmsPort || routes.Any(r => r.Enabled && r.Id != app.Id &&
                (r.Hostname.TrimEnd('.').Equals(app.Hostname, StringComparison.OrdinalIgnoreCase) ||
                 r.TargetPort == app.TargetPort && SameBackend(r.TargetHost, app.TargetHost))))
                throw new InvalidOperationException("Application Workspace needs its own hostname and private backend. Do not share a route with LMS or another service.");
        }
        foreach (var item in routes.Where(r => r.Enabled && r.AuthMode == EdgeGatewayAuthMode.Workspace))
        {
            if (item.TargetPort == lmsPort || routes.Any(r => r.Enabled && r.Id != item.Id &&
                (r.Hostname.Equals(item.Hostname, StringComparison.OrdinalIgnoreCase) ||
                 (r.TargetPort == item.TargetPort && (r.TargetHost.Equals("localhost", StringComparison.OrdinalIgnoreCase) ||
                  IPAddress.TryParse(r.TargetHost, out var address) && IPAddress.IsLoopback(address))))))
                throw new InvalidOperationException("A Workspace application needs its own hostname and private backend. Remove other published routes to this backend.");
        }
    }

    private static bool SameBackend(string left, string right)
    {
        if (left.Equals(right, StringComparison.OrdinalIgnoreCase)) return true;
        if (!IPAddress.TryParse(right, out var target)) return false;
        return left.Equals("localhost", StringComparison.OrdinalIgnoreCase) && IPAddress.IsLoopback(target) ||
               IPAddress.TryParse(left, out var other) && target.MapToIPv6().Equals(other.MapToIPv6());
    }

    public static string NormalizeTargetHost(string value)
    {
        var normalized = StripScheme(value).Trim().TrimEnd('/').ToLowerInvariant();
        if (string.IsNullOrWhiteSpace(normalized) ||
            normalized.Contains('/') ||
            normalized.Contains('\\') ||
            normalized.Contains(' ') ||
            normalized.Contains(':') && !IPAddress.TryParse(normalized, out _))
        {
            throw new InvalidOperationException("Enter only the backend host, IP address, or localhost. Put the scheme and port in their own fields.");
        }

        if (normalized.Equals("localhost", StringComparison.OrdinalIgnoreCase) ||
            IPAddress.TryParse(normalized, out _) ||
            IsValidHostname(normalized))
        {
            return normalized;
        }

        throw new InvalidOperationException("Enter a valid backend host, IP address, or localhost.");
    }

    public static int NormalizeTargetPort(int port)
    {
        if (port is < 1 or > 65535)
        {
            throw new InvalidOperationException("Enter a backend port between 1 and 65535.");
        }

        return port;
    }

    public static string NormalizePathPrefix(string? value)
    {
        var normalized = (value ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(normalized) || normalized == "/")
        {
            return string.Empty;
        }

        if (!normalized.StartsWith("/", StringComparison.Ordinal) ||
            normalized.Contains('\\') ||
            normalized.Contains("..", StringComparison.Ordinal))
        {
            throw new InvalidOperationException("Route path prefix must start with / and cannot contain traversal segments.");
        }

        return normalized.TrimEnd('/');
    }

    public static void ValidateRoute(EdgeGatewayRoute route)
    {
        var hostname = NormalizeHostname(route.Hostname);
        var domainName = NormalizeDomainName(route.DomainName);
        if (!hostname.Equals(domainName, StringComparison.OrdinalIgnoreCase) &&
            !hostname.EndsWith($".{domainName}", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("The route hostname must sit inside the selected domain.");
        }

        if (!string.IsNullOrEmpty(route.UpstreamSourceAddress) &&
            (!IPAddress.TryParse(route.UpstreamSourceAddress, out var source) ||
             source.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork ||
             source.Equals(IPAddress.Any) || source.Equals(IPAddress.Broadcast)))
        {
            throw new InvalidOperationException("Select a specific local IPv4 source address.");
        }

        _ = NormalizeTargetHost(route.TargetHost);
        if (route.VirtualMachineId is Guid guest &&
            (guest == Guid.Empty || route.AuthMode != EdgeGatewayAuthMode.RequireMfa ||
             !IPAddress.TryParse(route.TargetHost, out var target) || !IsPrivateWebAddress(target) ||
             IPAddress.IsLoopback(target) || target.IsIPv4MappedToIPv6 || target.ToString() != route.TargetHost ||
             route.TargetPort == 22 || route.TargetScheme == EdgeGatewayTargetScheme.Https && route.SkipUpstreamTlsVerification))
            throw new InvalidOperationException("VM services require a private guest address, MFA or passkey and verified HTTPS when selected. SSH cannot be published.");
        if (route.AuthMode == EdgeGatewayAuthMode.ApplicationWorkspace &&
            (hostname != route.Hostname || !hostname.Contains('.') || IPAddress.TryParse(hostname, out _) ||
             !IPAddress.TryParse(route.TargetHost, out var ip) || !IsPrivateWebAddress(ip) || ip.ToString() != route.TargetHost ||
             route.TargetPort is 2375 or 2376 or 2019 or 5443 || NormalizePathPrefix(route.TargetPathPrefix).Length != 0 ||
             route.SkipUpstreamTlsVerification || !string.IsNullOrWhiteSpace(route.UpstreamSourceAddress) ||
             !string.IsNullOrWhiteSpace(route.AllowedUsers) || !string.IsNullOrWhiteSpace(route.AllowedGroups)))
            throw new InvalidOperationException("Use a dedicated hostname, a private IP, verified backend TLS for HTTPS and no path prefix, source override or account lists. Set access in Application Workspace.");
        if (route.AuthMode == EdgeGatewayAuthMode.Workspace &&
            (!IPAddress.TryParse(route.TargetHost, out var backend) || !IPAddress.IsLoopback(backend) ||
             NormalizePathPrefix(route.TargetPathPrefix).Length != 0 || !string.IsNullOrWhiteSpace(route.AllowedGroups)))
            throw new InvalidOperationException("Workspace applications require a dedicated hostname, a loopback backend IP and Workspace group assignments.");
        _ = NormalizeTargetPort(route.TargetPort);
        _ = NormalizePathPrefix(route.TargetPathPrefix);

        if (!Enum.IsDefined(route.TargetScheme))
        {
            throw new InvalidOperationException("Choose http or https for the backend target.");
        }

        if (!Enum.IsDefined(route.AuthMode))
        {
            throw new InvalidOperationException("Choose a valid authentication policy.");
        }

        foreach (var entry in SplitList(route.AllowKnownIps))
        {
            if (!LinuxMadeSane.Core.Abstractions.NetworkAliasName.Reference(entry) && !TrustedNetworkMatcher.IsValidAddressOrCidr(entry))
            {
                throw new InvalidOperationException($"Allowed known IP entry '{entry}' is not a valid IP address or CIDR.");
            }
        }
    }

    public static string BuildTargetUrl(EdgeGatewayRoute route)
    {
        var scheme = route.TargetScheme == EdgeGatewayTargetScheme.Https ? "https" : "http";
        if (route.VirtualMachineId.HasValue || route.AuthMode == EdgeGatewayAuthMode.ApplicationWorkspace)
            return new UriBuilder(scheme, route.TargetHost, route.TargetPort).Uri.GetLeftPart(UriPartial.Authority);
        return $"{scheme}://{NormalizeTargetHost(route.TargetHost)}:{NormalizeTargetPort(route.TargetPort)}";
    }

    public static IReadOnlyList<string> SplitList(string? value) =>
        (value ?? string.Empty)
        .Split([',', '\n', '\r', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
        .Where(static item => !string.IsNullOrWhiteSpace(item))
        .Distinct(StringComparer.OrdinalIgnoreCase)
        .ToArray();

    public static string AddKnownIp(string? existingList, string address)
    {
        if (!IPAddress.TryParse(address, out var parsed))
        {
            throw new InvalidOperationException("The current client IP could not be determined.");
        }

        parsed = parsed.IsIPv4MappedToIPv6 ? parsed.MapToIPv4() : parsed;
        var entries = SplitList(existingList);
        if (entries.Any(entry =>
                (IPAddress.TryParse(entry, out var existing) &&
                 (existing.IsIPv4MappedToIPv6 ? existing.MapToIPv4() : existing).Equals(parsed)) ||
                (IPNetwork.TryParse(entry, out var network) && network.Contains(parsed))))
        {
            return existingList ?? string.Empty;
        }

        return string.Join(Environment.NewLine, entries.Append(parsed.ToString()));
    }

    private static string StripScheme(string? value)
    {
        var normalized = (value ?? string.Empty).Trim();
        if (normalized.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
        {
            normalized = normalized[7..];
        }
        else if (normalized.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            normalized = normalized[8..];
        }

        if (normalized.Contains('/') || normalized.Contains('\\'))
        {
            throw new InvalidOperationException("Enter only the hostname, without a URL path.");
        }

        return normalized;
    }

    private static bool IsValidHostname(string hostname)
    {
        if (hostname.Length is < 4 or > 253 ||
            hostname.Contains("..", StringComparison.Ordinal) ||
            hostname.StartsWith(".", StringComparison.Ordinal) ||
            hostname.EndsWith(".", StringComparison.Ordinal))
        {
            return false;
        }

        var labels = hostname.Split('.');
        if (labels.Length < 2)
        {
            return false;
        }

        return labels.All(static label =>
            label.Length is > 0 and <= 63 &&
            !label.StartsWith("-", StringComparison.Ordinal) &&
            !label.EndsWith("-", StringComparison.Ordinal) &&
            HostnameLabelRegex().IsMatch(label));
    }

    [GeneratedRegex("^[a-z0-9-]+$", RegexOptions.CultureInvariant)]
    private static partial Regex HostnameLabelRegex();
}
