// Copyright (c) 2026 LMS Developer. All rights reserved.
// Applicable licence and release scope: see LICENSE.md for details.
using System.Net;
using System.Net.Sockets;

namespace LinuxMadeSane.Web.Services;

// A saved SSH login says nothing about whether a host should have a public browser route.
internal static class LmsBrowserRoute
{
    internal static string Hostname(string address)
    {
        var value = address.Trim();
        if (Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.Scheme is "https" or "http" && uri.UserInfo.Length == 0)
            return uri.IdnHost;
        if (IPAddress.TryParse(value, out var ip)) return ip.ToString();
        if (Uri.CheckHostName(value) == UriHostNameType.Dns) return value;
        throw new DirectAccessChoice(null, "addressUnknown");
    }

    internal static async Task<bool> IsExternalAsync(string address, CancellationToken token,
        Func<string, CancellationToken, Task<IPAddress[]>>? resolve = null)
    {
        var name = Hostname(address);
        if (IPAddress.TryParse(name, out var ip)) return DirectLmsConnect.IsPublicAddress(ip);

        // Resolve on the source LMS, including names in public DNS zones with private LAN answers.
        // An indeterminate destination must never enable the relay fallback.
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(5));
        IPAddress[] addresses;
        try
        {
            resolve ??= Dns.GetHostAddressesAsync;
            addresses = await resolve(name, deadline.Token).WaitAsync(deadline.Token);
        }
        catch (SocketException) { throw new DirectAccessChoice(name, "addressUnknown"); }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new DirectAccessChoice(name, "addressUnknown");
        }
        if (addresses.Length == 0) throw new DirectAccessChoice(name, "addressUnknown");
        var external = addresses.Count(DirectLmsConnect.IsPublicAddress);
        if (external == 0) return false;
        if (external != addresses.Length) throw new DirectAccessChoice(name, "mixedAddress");
        return DirectLmsConnect.IsPublishedName(name);
    }
}
