// Copyright (c) 2026 LMS Developer. All rights reserved.
// Applicable licence and release scope: see LICENSE.md for details.

using LinuxMadeSane.Application.Services;
using LinuxMadeSane.Core.Abstractions;
using LinuxMadeSane.Core.Models;

namespace LinuxMadeSane.Web.Services;

public sealed class InitialSetupAccessService(
    ISecurityUserStore users,
    ISecurityPasskeyStore passkeys,
    ITrustedNetworkStore networks,
    ITrustedNetworkAccessService networkAccess,
    TemporarySetupAuthorizationService authorization,
    LocalAccessRecoveryService recovery,
    InstallationAdministrator? installation = null,
    IMessagingEmailSettingsStore? messaging = null)
{
    public Task<bool> HasUsableLoginAsync(CancellationToken token = default) => HasLoginAsync(false, token);

    // Email-only accounts may still sign in, even though setup and retirement
    // require a permanent authenticator or passkey.
    public Task<bool> HasSignInMethodAsync(CancellationToken token = default) => HasLoginAsync(true, token);

    private async Task<bool> HasLoginAsync(bool includeEmail, CancellationToken token)
    {
        var hasEmail = false;
        foreach (var user in (await users.ListAsync(token)).Where(user => user.IsEnabled))
        {
            if (!string.IsNullOrWhiteSpace(user.OtpSecretReference) || (await passkeys.ListByUserAsync(user.Id, token)).Count > 0)
                return true;
            hasEmail |= !string.IsNullOrWhiteSpace(user.Email);
        }
        return includeEmail && hasEmail && messaging != null &&
            EmailMfaAuthenticationService.CanSendEmailChallenge(await messaging.GetAsync(token));
    }

    public async Task<bool> CanShowMigrationAsync(HttpContext context) =>
        (await networkAccess.EvaluateAsync(context.Connection.RemoteIpAddress, context.Request.Host.Host, context.RequestAborted))
            is { IsTrusted: true, IsAllowed: true } &&
        !await HasSignInMethodAsync(context.RequestAborted);

    public async Task<bool> HasRecoveryAccessAsync(HttpContext context)
    {
        if (authorization.GetAuthorizationId(context.Request) is not { } grant) return false;
        if (installation != null && await installation.ValidConsoleRecoveryAsync(grant, context.RequestAborted))
        {
            context.Items[typeof(ConsoleSetupGrant)] = grant;
            return true;
        }
        return (installation == null || await installation.StatusAsync(context.RequestAborted) == null) &&
               await recovery.IsTemporarySetupSessionActiveAsync(grant, context.RequestAborted);
    }

    public async Task<bool> CanConfigureAsync(HttpContext context) =>
        ManagementAccess.Named(context.User) ||
        context.User.Identity?.IsAuthenticated == true && context.User.HasClaim(c => c.Type == InstallationAdministrator.SessionClaim) ||
        await HasRecoveryAccessAsync(context);

    public async Task<TrustedNetworkEntry?> GetCurrentLocalNetworkAsync(HttpContext context)
    {
        // Never offer an anonymous public fallback or take a browser-supplied rule ID.
        if (!LocalRequestTargetEvaluator.IsLocal(context.Connection.RemoteIpAddress?.ToString())) return null;
        var entry = TrustedNetworkMatcher.Match(context.Connection.RemoteIpAddress, await networks.ListAsync(context.RequestAborted));
        return entry is { IsEnabled: true } && entry.AddressOrCidr is not ("0.0.0.0/0" or "::/0") ? entry : null;
    }
}
