// Copyright (c) 2026 LMS Developer. All rights reserved.
// Applicable licence and release scope: see LICENSE.md for details.

// Copyright (c) 2026 LMS Developer. All rights reserved.
using System.Security.Claims;
using System.Text.Json;
using LinuxMadeSane.Core.Abstractions;
using LinuxMadeSane.Core.Models;

namespace LinuxMadeSane.Web.Services;

internal static class BackgroundAccountLink
{
    internal static async Task<SecurityUser?> OperatorAsync(ClaimsPrincipal principal, IServiceProvider services, CancellationToken token)
    {
        if (LmsAccountPairings.Account(principal) is not Guid actor || actor == Guid.Empty ||
            !long.TryParse(principal.FindFirstValue("auth_time"), out var time)) return null;
        var user = await services.GetRequiredService<ISecurityUserStore>().GetAsync(actor, token);
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        return user is { IsEnabled: true } && user.Id == actor && time <= now &&
            time > now - 60L * SecuritySessionPolicy.NormalizeSessionLifetimeMinutes(user.SessionLifetimeMinutes) ? user : null;
    }

    // The SSH credential belongs to the host. Only a named, MFA-authenticated
    // operator can use a destination-approved mapping or a provisioned grant.
    internal static async Task<bool> TryLinkAsync(IServiceProvider services, Guid hostId, DirectOffer offer,
        string origin, ClaimsPrincipal? principal, Func<string,CancellationToken,Task<string?>> send, CancellationToken token)
    {
        if (principal == null || await OperatorAsync(principal, services, token) is not { } user) return false;
        var actor = user.Id;
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();

        var issuer = await services.GetRequiredService<LocalInstanceIdentityService>().GetOrCreateAsync(token);
        var request = new LmsPairingRequest(origin, actor, issuer.PublicKeyFingerprint, offer.Fingerprint, now, Guid.NewGuid());
        if (LmsPairingRequest.Read(request.Encode()) == null) return false;
        var config = services.GetRequiredService<IConfiguration>();
        var key = $"DirectConnect:AccountLinks:{hostId:N}:{actor:N}:{offer.Fingerprint}";
        var approved = config[key + ":Origin"] == origin && Guid.TryParse(config[key + ":Account"], out var id)
            && id != Guid.Empty ? id : (Guid?)null;
        if (!await ConfirmAsync(request, approved, send, token)) return false;
        services.GetRequiredService<LmsAccountPairings>().Pin(hostId, actor, offer.Fingerprint);
        return true;
    }

    internal static async Task<bool> ConfirmAsync(LmsPairingRequest request, Guid? approved,
        Func<string,CancellationToken,Task<string?>> send, CancellationToken token)
    {
        async Task<HostAccountChoices?> Exchange(Guid? select)
        {
            var data = await send(JsonSerializer.Serialize(new HostLinkOperation(request.Encode(), select, CreateOnly: true)), token);
            return string.IsNullOrWhiteSpace(data) ? null : JsonSerializer.Deserialize<HostAccountChoices>(data, JsonSerializerOptions.Web);
        }

        var current = await Exchange(null);
        if (current?.Accounts == null) return false;
        // A saved mapping is authoritative. Never replace it implicitly, and
        // never infer a remote administrator from account count or email.
        if (current.Selected is Guid linked)
            return linked != Guid.Empty && (approved == null || approved == linked) &&
                current.Accounts.Count(u => u.Id == linked) == 1;
        if (approved is not Guid target || target == Guid.Empty || current.Accounts.Count(u => u.Id == target) != 1)
            return false;
        var saved = await Exchange(target);
        return saved?.Selected == target && saved.Accounts?.Count(u => u.Id == target) == 1;
    }
}
