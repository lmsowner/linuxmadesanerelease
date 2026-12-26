// Copyright (c) 2026 LMS Developer. All rights reserved.
// Applicable licence and release scope: see LICENSE.md for details.
using System.Net;
using LinuxMadeSane.Core.Abstractions;

namespace LinuxMadeSane.Web.Services;

internal static class LanBrowserConnect
{
    // Unlike a published name, a native LMS listener is always identified by host AND port.
    private const int Port = 5443;

    private static bool PrivateAddress(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        var bytes = address.GetAddressBytes();
        if (bytes.Length == 16) return (bytes[0] & 0xfe) == 0xfc;
        return bytes[0] == 10 || bytes[0] == 172 && bytes[1] is >= 16 and <= 31 ||
            bytes[0] == 192 && bytes[1] == 168 || bytes[0] == 100 && bytes[1] is >= 64 and <= 127;
    }

    internal static bool IsAuthority(string? authority) =>
        authority is { Length: > 0 and <= 260 } &&
        Uri.TryCreate("https://" + authority, UriKind.Absolute, out var uri) &&
        uri.Port == Port && uri.Authority.Equals(authority, StringComparison.OrdinalIgnoreCase) && !uri.IsLoopback &&
        (IPAddress.TryParse(uri.IdnHost, out var ip) ? PrivateAddress(ip) : uri.HostNameType == UriHostNameType.Dns);

    internal static bool DirectListener(HttpContext context)
    {
        var request = context.Request;
        if (!request.IsHttps || !IsAuthority(request.Host.Value) || context.Connection.LocalPort != Port ||
            context.Connection.LocalIpAddress is not { } local || !PrivateAddress(local) ||
            context.Connection.RemoteIpAddress is not { } remote || !PrivateAddress(remote) ||
            context.Items[Program.OriginalConnectionRemoteIpAddressItemKey] is IPAddress original && !original.Equals(remote) ||
            request.Headers.ContainsKey("X-Original-Host") || request.Headers.ContainsKey("X-Original-Proto") ||
            request.Headers.ContainsKey("X-Forwarded-Host") || request.Headers.ContainsKey("X-Forwarded-Proto")) return false;
        return !IPAddress.TryParse(request.Host.Host.Trim('[', ']'), out var address) ||
            address.MapToIPv6().Equals(local.MapToIPv6());
    }

    // The sign-in endpoint is anonymous. Apply the actual browser's access rule here,
    // independently of the rule that admitted the source LMS health probe.
    internal static async Task<bool> AllowedAsync(HttpContext context)
    {
        if (!DirectListener(context)) return false;
        var access = await context.RequestServices.GetRequiredService<ITrustedNetworkAccessService>()
            .EvaluateAsync(context.Connection.RemoteIpAddress, context.Request.Host.Host, context.RequestAborted);
        return access.IsAllowed && (access.IsTrusted || access.RequiresAuthentication);
    }
}
