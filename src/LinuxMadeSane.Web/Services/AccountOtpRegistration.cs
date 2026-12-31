// Copyright (c) 2026 LMS Developer. All rights reserved.
// Applicable licence and release scope: see LICENSE.md for details.
using LinuxMadeSane.Application.Interfaces;
using LinuxMadeSane.Application.Services;
using LinuxMadeSane.Core.Abstractions;
using LinuxMadeSane.Core.Models;
using LinuxMadeSane.Infrastructure.Persistence;
using LinuxMadeSane.Core.Security;

namespace LinuxMadeSane.Web.Services;

public sealed class AccountOtpRegistration(IServiceScopeFactory scopes)
{
    // Held only by the open server-side dialog. Cancelling discards the candidate secret.
    internal sealed class PendingReset(SecurityUser user)
    {
        internal Guid UserId => user.Id;
        internal string PreviousReference => user.OtpSecretReference;
        internal string Secret { get; } = TotpAuthenticator.GenerateSecret();
        internal DateTimeOffset Expires { get; } = DateTimeOffset.UtcNow.AddMinutes(10);
        internal string OtpUri => TotpAuthenticator.BuildOtpUri(user.Email, Secret, TotpAuthenticator.LocalAccountIssuer);
    }

    internal async Task<PendingReset> BeginResetAsync(Guid userId)
    {
        PortalOperationGuard.Demand(PortalOperation.AccountChange);
        await using var scope = scopes.CreateAsyncScope();
        var user = await scope.ServiceProvider.GetRequiredService<ISecurityUserStore>().GetAsync(userId);
        return new(user ?? throw new InvalidOperationException("This LMS account no longer exists."));
    }

    internal async Task<EmailDeliveryResult> ConfirmResetAsync(PendingReset pending, string code, string loginUrl)
    {
        PortalOperationGuard.Demand(PortalOperation.AccountChange);
        if (pending.Expires <= DateTimeOffset.UtcNow)
            throw new InvalidOperationException("This QR code expired. Close this dialog and select Reset OTP again.");
        VerifyCode(pending.Secret, code);

        await using var scope = scopes.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var db = services.GetRequiredService<LinuxMadeSaneDbContext>();
        var users = services.GetRequiredService<ISecurityUserStore>();
        var secrets = services.GetRequiredService<ISecretStore>();
        SecurityUser user;
        await using (var transaction = await db.Database.BeginTransactionAsync())
        {
            user = await users.GetAsync(pending.UserId) ?? throw new InvalidOperationException("This LMS account no longer exists.");
            if (user.OtpSecretReference != pending.PreviousReference)
                throw new InvalidOperationException("This account’s authenticator has changed. Close this dialog and select Reset OTP again.");
            var reference = await secrets.StoreSecretAsync(pending.Secret, $"security-user-otp:{user.Email}");
            await users.SaveAsync(user with { OtpSecretReference = reference, UpdatedAtUtc = DateTimeOffset.UtcNow });
            if (!string.IsNullOrEmpty(user.OtpSecretReference))
                await secrets.DeleteSecretAsync(user.OtpSecretReference);
            await transaction.CommitAsync();
        }
        return await services.GetRequiredService<ISecuritySettingsService>().SendConfirmedOtpResetEmailAsync(user, pending.Secret, loginUrl);
    }

    internal async Task VerifyCreatedAccountAsync(Guid userId, string code)
    {
        PortalOperationGuard.Demand(PortalOperation.AccountChange);
        await using var scope = scopes.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var user = await services.GetRequiredService<ISecurityUserStore>().GetAsync(userId);
        var secret = user is null ? null : await services.GetRequiredService<ISecretStore>().ResolveSecretAsync(user.OtpSecretReference);
        if (string.IsNullOrEmpty(secret))
            throw new InvalidOperationException("This account’s authenticator is unavailable.");
        VerifyCode(secret, code);
    }

    private static void VerifyCode(string secret, string code)
    {
        if (code.Length != 6 || !code.All(char.IsAsciiDigit) || !TotpAuthenticator.ValidateCode(secret, code))
            throw new InvalidOperationException("That code did not verify. Enter the current six-digit code from this QR code.");
    }
}
