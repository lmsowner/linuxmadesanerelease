// Copyright (c) 2026 LMS Developer. All rights reserved.
// Applicable licence and release scope: see LICENSE.md for details.

// Copyright (c) 2026 LMS Developer. See LICENSE.
using System.Net;
using System.Security.Claims;
using LinuxMadeSane.Application.Services.EdgeGateway;
using LinuxMadeSane.Core.Enums;
using LinuxMadeSane.Core.Models.Cloudflare;

namespace LinuxMadeSane.Web.NativeWorkspace;

internal sealed record WebOrigin(string Address, string Target)
{
    // The browser sees the discovered hostname. Only its approved IP is dialled, even after a DNS change.
    public string Key => LinuxMadeSane.NativeWorkspace.Wire.Hash(Address + "|" + Target);
    public Uri Uri => new(Address);
    public bool Allows(Uri url) => url.UserInfo.Length == 0 && url.IdnHost == Uri.IdnHost && url.Port == Uri.Port &&
        (url.Scheme == Uri.Scheme || url.Scheme == (Uri.Scheme == "https" ? "wss" : "ws"));

    internal static bool Internal(IPAddress ip) => EdgeGatewayRouteValidator.IsPrivateWebAddress(ip);

    internal bool CanProxy(int[] reservedPorts) =>
        IPAddress.TryParse(Target, out var ip) && Internal(ip) &&
        Uri.Scheme is "http" or "https" && Uri.Port is not (5443 or 2019 or 2375 or 2376) &&
        !reservedPorts.Contains(Uri.Port);

    internal bool EligibleEventService(IReadOnlyList<LocalHttpServiceEndpoint> services, int[] reservedPorts, bool local)
    {
        if (!CanProxy(reservedPorts)) return false;
        var matches = services.Where(s => s.Port == Uri.Port &&
            IPAddress.TryParse(s.IpAddress ?? s.Host, out var ip) && ip.ToString() == Target).ToArray();
        if (matches.Any(s => s.Exposure is DiscoveryExposure.UnsafeToExpose or DiscoveryExposure.InternalOnly))
            return false;
        // A streaming listener may never finish a discovery probe. On LMS itself,
        // require an explicit, eligible discovery result even for a second port.
        return (!local && matches.Length == 0) || Choices(matches, reservedPorts).Any(c => c.Origin == this);
    }

    public static IEnumerable<WebChoice> Choices(IEnumerable<LocalHttpServiceEndpoint> services, int[] reservedPorts)
    {
        var unique = new HashSet<string>();
        foreach (var service in services)
        {
            if (service.Exposure is DiscoveryExposure.UnsafeToExpose or DiscoveryExposure.InternalOnly ||
                service.Scheme is not ("http" or "https") || service.Port is < 1 or > 65535 or 2375 or 2376 or 2019 ||
                service.StatusCode is < 200 or >= 500 ||
                !IPAddress.TryParse(service.IpAddress ?? service.Host, out var ip) || !Internal(ip) ||
                reservedPorts.Contains(service.Port) && (IPAddress.IsLoopback(ip) || service.Scope == "Localhost")) continue;

            var label = LocalHttpServiceDiscoveryRanking.PickerLabel(service);
            var host = service.Host.TrimEnd('.').ToLowerInvariant();
            var names = new List<string> { ip.ToString() };
            if (Uri.CheckHostName(host) == UriHostNameType.Dns && host.Length <= 253 &&
                host.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '.') &&
                !IPAddress.TryParse(host, out _) && !host.EndsWith(".invalid", StringComparison.Ordinal))
                names.Add(host);
            foreach (var name in names)
            {
                var url = new UriBuilder(service.Scheme, name, service.Port).Uri;
                var origin = new WebOrigin(url.GetLeftPart(UriPartial.Authority), ip.ToString());
                if (unique.Add(origin.Key)) yield return new(origin, label, service.Scope);
            }
        }
    }
}

internal sealed record WebChoice(WebOrigin Origin, string Label, string Scope);

internal sealed record WebPublication(Guid Id, Guid Publisher, string Name, WebOrigin Origin,
    string Entry, EdgeGatewayAuthMode Mode, WebOrigin[] Additional)
{
    // A trusted network can publish without an account. Keep the approver separate from the audit identity.
    public Guid? ApprovalUserId { get; init; }
    public BrowserProxy? Browser { get; init; }
    public bool LocalProxy { get; init; }
    internal string? OpeningKey => Browser?.Key ?? (LocalProxy ? "local" : null);
    internal string OpeningMode => OpeningKey == null ? "compatibility" : "browser";
    internal bool CanProxy(int[] reservedPorts) => Origins.All(o => o.CanProxy(reservedPorts));

    // A device may redirect /events to a separate listener on its own IP.
    // Only propose the origin. Never persist a stream path, token or query string.
    internal WebOrigin? EventService(Uri url, int[] reservedPorts)
    {
        if (OpeningKey != null || Additional.Length >= 4 || !url.IsAbsoluteUri ||
            url.Scheme != Origin.Uri.Scheme || url.Port < 1 || url.UserInfo.Length != 0 || Allows(url))
            return null;
        var host = url.IdnHost;
        if (host != Origin.Uri.IdnHost && host != Origin.Target) return null;
        var service = new WebOrigin(new UriBuilder(url.Scheme, host, url.Port).Uri.GetLeftPart(UriPartial.Authority), Origin.Target);
        return service.CanProxy(reservedPorts) && !Origins.Any(o => o.Uri.IdnHost == host && o.Target != service.Target)
            ? service : null;
    }
    public string Url => Origin.Address + Entry;
    public IEnumerable<WebOrigin> Origins => Additional.Prepend(Origin);
    public bool Allows(Uri uri) => Origins.Any(o => o.Allows(uri));

    public bool AcceptsSession(ClaimsPrincipal user) => Mode is EdgeGatewayAuthMode.PassThrough or EdgeGatewayAuthMode.TemporaryIpApproval ||
        user.Identity?.IsAuthenticated == true && Mode switch
        {
            EdgeGatewayAuthMode.RequireLogin => true,
            EdgeGatewayAuthMode.RequireMfa => EdgeGatewayService.IsMfaOrPasskeySatisfied(user),
            EdgeGatewayAuthMode.RequirePasskey => EdgeGatewayService.IsPasskeySatisfied(user),
            _ => false
        };

    public string Policy => Mode switch
    {
        EdgeGatewayAuthMode.PassThrough => "Workspace access",
        EdgeGatewayAuthMode.TemporaryIpApproval => "Temporary IP approval",
        EdgeGatewayAuthMode.RequireLogin => "LMS sign-in",
        EdgeGatewayAuthMode.RequireMfa => "MFA or passkey",
        EdgeGatewayAuthMode.RequirePasskey => "Passkey only",
        _ => "Blocked"
    };

    public static WebPublication? Create(Guid publisher, IReadOnlyList<WebChoice> choices, string key,
        string name, string entry, string policy, IEnumerable<string> additional)
    {
        name = name.Trim();
        var origin = choices.FirstOrDefault(c => c.Origin.Key == key)?.Origin;
        var extras = additional.Where(x => x.Length > 0 && x != key).Distinct().ToArray();
        if (origin == null || extras.Length > 4 || name.Length is < 1 or > 80 || name.Any(char.IsControl) ||
            entry.Length is < 1 or > 2048 || !entry.StartsWith('/') || entry.StartsWith("//", StringComparison.Ordinal) ||
            entry.Any(c => char.IsControl(c) || c == '\\') ||
            !Uri.TryCreate(origin.Address + entry, UriKind.Absolute, out var uri) || !origin.Allows(uri) ||
            policy is not ("RequireMfa" or "RequirePasskey" or "RequireLogin" or "PassThrough" or "TemporaryIpApproval")) return null;
        var allowed = choices.Where(c => extras.Contains(c.Origin.Key)).Select(c => c.Origin).ToArray();
        if (allowed.Length != extras.Length || allowed.Prepend(origin).GroupBy(o => o.Uri.IdnHost)
                .Any(g => g.Select(o => o.Target).Distinct().Count() > 1)) return null;
        return new(Guid.NewGuid(), publisher, name, origin, entry, Enum.Parse<EdgeGatewayAuthMode>(policy), allowed);
    }
}
