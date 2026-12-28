// Copyright (c) 2026 LMS Developer. All rights reserved.
// Applicable licence and release scope: see LICENSE.md for details.

using System.Security.Claims;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Fido2NetLib;
using Fido2NetLib.Objects;
using Fido2NetLib.Serialization;
using LinuxMadeSane.Application.Services;
using LinuxMadeSane.Core.Abstractions;
using LinuxMadeSane.Core.Models;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.Extensions.Caching.Memory;

namespace LinuxMadeSane.Web.Services;

public sealed class PasskeyAuthenticationService(
    ISecurityUserStore userStore,
    ISecurityPasskeyStore passkeyStore,
    IMemoryCache memoryCache,
    ILogger<PasskeyAuthenticationService> logger, string realm = "LMS")
{
    private const string RegistrationStatePrefix = "passkeys:registration:";
    private const string AssertionStatePrefix = "passkeys:assertion:";
    private static readonly TimeSpan FreshOtpEnrollmentWindow = TimeSpan.FromMinutes(5);
    private static readonly JsonSerializerOptions PasskeyDeserializeOptions = BuildPasskeyDeserializeOptions();

    public async Task<bool> HasRegisteredPasskeysAsync(CancellationToken cancellationToken = default)
    {
        var users = await userStore.ListAsync(cancellationToken);
        foreach (var user in users.Where(user => user.IsEnabled))
        {
            if ((await passkeyStore.ListByUserAsync(user.Id, cancellationToken)).Count > 0)
            {
                return true;
            }
        }

        return false;
    }

    public async Task<IReadOnlyList<SecurityPasskeyCredential>> ListForPrincipalAsync(
        ClaimsPrincipal principal,
        CancellationToken cancellationToken)
    {
        var user = await ResolvePrincipalUserAsync(principal, cancellationToken);
        return user is null
            ? []
            : await ListForUserAsync(user.Id, cancellationToken);
    }

    public async Task<IReadOnlyList<SecurityPasskeyCredential>> ListForUserAsync(
        Guid userId,
        CancellationToken cancellationToken)
    {
        var keys = await passkeyStore.ListByUserAsync(userId, cancellationToken);
        return keys.Select(key => IsLegacyDeviceName(key.FriendlyName)
            ? key with { FriendlyName = $"{TotpAuthenticator.LocalAccountIssuer} · {key.CreatedAtUtc.UtcDateTime:yyyy-MM-dd HH:mm:ss} UTC" }
            : key).ToArray();
    }

    private static bool IsLegacyDeviceName(string name) =>
        string.Equals(name.Trim(), "This device", StringComparison.OrdinalIgnoreCase);

    public static string SuggestFriendlyName(IReadOnlyList<SecurityPasskeyCredential> keys)
    {
        var server = TotpAuthenticator.LocalAccountIssuer;
        var existing = keys.Select(key => key.FriendlyName).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var suggestion = server;
        for (var number = 2; existing.Contains(suggestion); number++)
            suggestion = $"{server} {number}";
        return suggestion;
    }

    public async Task<bool> ShouldOfferPasskeySetupAsync(Guid userId, CancellationToken cancellationToken)
    {
        var user = await userStore.GetAsync(userId, cancellationToken);
        if (user is null || !user.IsEnabled)
        {
            return false;
        }

        var passkeys = await passkeyStore.ListByUserAsync(user.Id, cancellationToken);
        return passkeys.Count == 0;
    }

    public async Task<PasskeyOperationResult> DeleteAsync(
        ClaimsPrincipal principal,
        Guid passkeyId,
        CancellationToken cancellationToken)
    {
        var user = await ResolvePrincipalUserAsync(principal, cancellationToken);
        if (principal.Identity?.IsAuthenticated != true || user is null || !user.IsEnabled)
        {
            return new PasskeyOperationResult(false, "You need to be signed in.");
        }

        return await RevokeForAccountAsync(user.Id, passkeyId, cancellationToken);
    }

    // Called by the account-management UI after its administrator access check.
    // A null passkey ID revokes all currently registered keys for this account only.
    public async Task<PasskeyOperationResult> RevokeForAccountAsync(
        Guid userId, Guid? passkeyId, CancellationToken cancellationToken = default)
    {
        if (await userStore.GetAsync(userId, cancellationToken) is null)
            return new(false, "The LMS account was not found.");

        var passkeys = await passkeyStore.ListByUserAsync(userId, cancellationToken);
        var selected = passkeyId is { } id ? passkeys.Where(key => key.Id == id).ToArray() : passkeys.ToArray();
        if (passkeyId.HasValue && selected.Length == 0)
        {
            return new PasskeyOperationResult(false, "The passkey was not found for this account.");
        }

        foreach (var passkey in selected)
            await passkeyStore.DeleteAsync(passkey.Id, cancellationToken);

        logger.LogInformation("Revoked {PasskeyCount} passkey(s) for LMS account {UserId}.", selected.Length, userId);
        return new(true, passkeyId.HasValue ? "Passkey revoked." : $"All passkeys revoked ({selected.Length}).");
    }

    public async Task<PasskeyOptionsResult> BuildAuthenticatedRegistrationOptionsAsync(
        ClaimsPrincipal principal,
        string friendlyName,
        HttpRequest request,
        CancellationToken cancellationToken)
    {
        var user = await ResolvePrincipalUserAsync(principal, cancellationToken);
        if (user is null || !user.IsEnabled)
        {
            return PasskeyOptionsResult.Fail("Sign in with MFA before setting up a passkey.");
        }

        if (!HasFreshStrongMfaSession(principal))
        {
            return PasskeyOptionsResult.Fail("Verify with your authenticator code, or sign in with a passkey again, before adding a passkey.");
        }

        return await BuildRegistrationOptionsForUserAsync(
            user,
            friendlyName,
            request,
            administratorEnrollment: false,
            cancellationToken);
    }

    public async Task<PasskeyOptionsResult> BuildAdministratorRegistrationOptionsAsync(
        Guid targetUserId,
        string friendlyName,
        HttpRequest request,
        CancellationToken cancellationToken)
    {
        var user = await userStore.GetAsync(targetUserId, cancellationToken);
        if (user is null || !user.IsEnabled)
        {
            return PasskeyOptionsResult.Fail("The selected LMS account is not available.");
        }

        return await BuildRegistrationOptionsForUserAsync(
            user,
            friendlyName,
            request,
            administratorEnrollment: true,
            cancellationToken);
    }

    private async Task<PasskeyOptionsResult> BuildRegistrationOptionsForUserAsync(
        SecurityUser user,
        string friendlyName,
        HttpRequest request,
        bool administratorEnrollment,
        CancellationToken cancellationToken)
    {
        var fido = BuildFido(request);
        var existingPasskeys = await passkeyStore.ListByUserAsync(user.Id, cancellationToken);
        var fidoUser = new Fido2User
        {
            Id = user.Id.ToByteArray(),
            Name = user.Email,
            DisplayName = user.Email
        };

        var credentialOptions = fido.RequestNewCredential(new RequestNewCredentialParams
        {
            User = fidoUser,
            ExcludeCredentials = existingPasskeys
                .Select(passkey => new PublicKeyCredentialDescriptor(PasskeyBase64Url.Decode(passkey.CredentialId)))
                .ToArray(),
            AuthenticatorSelection = new AuthenticatorSelection
            {
                ResidentKey = ResidentKeyRequirement.Required,
                UserVerification = UserVerificationRequirement.Required
            },
            AttestationPreference = AttestationConveyancePreference.None
        });

        var stateId = Guid.NewGuid().ToString("N");
        var displayName = string.IsNullOrWhiteSpace(friendlyName) || IsLegacyDeviceName(friendlyName)
            ? SuggestFriendlyName(existingPasskeys)
            : friendlyName.Trim();

        memoryCache.Set(
            $"{RegistrationStatePrefix}{realm}:{stateId}",
            new PasskeyRegistrationState(user.Id, displayName, credentialOptions, administratorEnrollment),
            TimeSpan.FromMinutes(5));

        return new PasskeyOptionsResult(true, null, stateId, SerializeCredentialOptions(credentialOptions));
    }

    public async Task<PasskeyOperationResult> CompleteRegistrationAsync(
        ClaimsPrincipal principal,
        string stateId,
        string credentialJson,
        HttpRequest request,
        CancellationToken cancellationToken)
    {
        return await CompleteRegistrationCoreAsync(
            principal,
            stateId,
            credentialJson,
            request,
            administratorEnrollment: false,
            cancellationToken);
    }

    public async Task<PasskeyOperationResult> CompleteAdministratorRegistrationAsync(
        string stateId,
        string credentialJson,
        HttpRequest request,
        CancellationToken cancellationToken)
    {
        return await CompleteRegistrationCoreAsync(
            null,
            stateId,
            credentialJson,
            request,
            administratorEnrollment: true,
            cancellationToken);
    }

    private async Task<PasskeyOperationResult> CompleteRegistrationCoreAsync(
        ClaimsPrincipal? principal,
        string stateId,
        string credentialJson,
        HttpRequest request,
        bool administratorEnrollment,
        CancellationToken cancellationToken)
    {
        if (!memoryCache.TryGetValue<PasskeyRegistrationState>(
                $"{RegistrationStatePrefix}{realm}:{stateId}",
                out var state) ||
            state is null)
        {
            return new PasskeyOperationResult(false, "The passkey setup request has expired.");
        }

        if (state.AdministratorEnrollment != administratorEnrollment)
        {
            memoryCache.Remove($"{RegistrationStatePrefix}{realm}:{stateId}");
            return new PasskeyOperationResult(false, "The passkey setup context was not valid.");
        }

        var targetUser = administratorEnrollment
            ? await userStore.GetAsync(state.UserId, cancellationToken)
            : await ResolvePrincipalUserAsync(principal!, cancellationToken);
        if (targetUser is null || !targetUser.IsEnabled)
        {
            memoryCache.Remove($"{RegistrationStatePrefix}{realm}:{stateId}");
            return new PasskeyOperationResult(false, administratorEnrollment
                ? "The selected LMS account is no longer available."
                : "Sign in before completing passkey setup.");
        }

        if (!administratorEnrollment && targetUser.Id != state.UserId)
        {
            memoryCache.Remove($"{RegistrationStatePrefix}{realm}:{stateId}");
            logger.LogWarning(
                "Passkey registration account changed between setup and completion. Expected {ExpectedUserId}; received {CurrentUserId}.",
                state.UserId,
                targetUser.Id);
            return new PasskeyOperationResult(
                false,
                "The signed-in LMS account changed. Start passkey setup again for this account.");
        }

        var attestationResponse = JsonSerializer.Deserialize<AuthenticatorAttestationRawResponse>(
            credentialJson,
            PasskeyDeserializeOptions);
        if (attestationResponse is null)
        {
            return new PasskeyOperationResult(false, "The passkey response was not valid.");
        }

        try
        {
            var fido = BuildFido(request);
            var result = await fido.MakeNewCredentialAsync(new MakeNewCredentialParams
            {
                AttestationResponse = attestationResponse,
                OriginalOptions = state.Options,
                IsCredentialIdUniqueToUserCallback = async (credentialIdUserParams, token) =>
                {
                    var credentialId = PasskeyBase64Url.Encode(credentialIdUserParams.CredentialId);
                    return !await passkeyStore.CredentialIdExistsAsync(credentialId, token);
                }
            }, cancellationToken);

            var now = DateTimeOffset.UtcNow;
            await passkeyStore.SaveAsync(new SecurityPasskeyCredential(
                Guid.NewGuid(),
                targetUser.Id,
                PasskeyBase64Url.Encode(result.Id),
                PasskeyBase64Url.Encode(result.PublicKey),
                PasskeyBase64Url.Encode(result.User.Id),
                result.SignCount,
                state.FriendlyName,
                result.IsBackedUp,
                now,
                now,
                null), cancellationToken);

            memoryCache.Remove($"{RegistrationStatePrefix}{realm}:{stateId}");
            return new PasskeyOperationResult(true, "Passkey added.");
        }
        catch (Exception exception)
        {
            logger.LogWarning(exception, "Passkey registration failed for local LMS user {UserId}.", targetUser.Id);
            return new PasskeyOperationResult(false, "The passkey could not be verified.");
        }
    }

    public Task<PasskeyOptionsResult> BuildLoginOptionsAsync(
        HttpRequest request,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        IReadOnlyList<PublicKeyCredentialDescriptor> allowedCredentials = [];
        var fido = BuildFido(request);
        var assertionOptions = fido.GetAssertionOptions(new GetAssertionOptionsParams
        {
            AllowedCredentials = allowedCredentials,
            UserVerification = UserVerificationRequirement.Required
        });

        var stateId = Guid.NewGuid().ToString("N");
        memoryCache.Set(
            $"{AssertionStatePrefix}{realm}:{stateId}",
            new PasskeyAssertionState(assertionOptions),
            TimeSpan.FromMinutes(5));

        return Task.FromResult(new PasskeyOptionsResult(true, null, stateId, SerializeAssertionOptions(assertionOptions)));
    }

    public async Task<PasskeyLoginResult> CompleteLoginAsync(
        string stateId,
        string credentialJson,
        HttpRequest request,
        CancellationToken cancellationToken)
    {
        if (!memoryCache.TryGetValue<PasskeyAssertionState>(
                $"{AssertionStatePrefix}{realm}:{stateId}",
                out var state) ||
            state is null)
        {
            return PasskeyLoginResult.Fail("The passkey sign-in request has expired.");
        }

        var assertionResponse = JsonSerializer.Deserialize(
            credentialJson,
            FidoModelSerializerContext.Default.AuthenticatorAssertionRawResponse);
        if (assertionResponse is null || string.IsNullOrWhiteSpace(assertionResponse.Id))
        {
            return PasskeyLoginResult.Fail("The passkey response was not valid.");
        }

        var credential = await passkeyStore.GetByCredentialIdAsync(assertionResponse.Id, cancellationToken);
        if (credential is null)
        {
            return PasskeyLoginResult.Fail("The passkey was not recognised.");
        }

        var user = await userStore.GetAsync(credential.UserId, cancellationToken);
        if (user is null || !user.IsEnabled)
        {
            return PasskeyLoginResult.Fail("The LMS account is disabled.");
        }

        try
        {
            var fido = BuildFido(request);
            var result = await fido.MakeAssertionAsync(new MakeAssertionParams
            {
                AssertionResponse = assertionResponse,
                OriginalOptions = state.Options,
                StoredPublicKey = PasskeyBase64Url.Decode(credential.PublicKey),
                StoredSignatureCounter = credential.SignatureCounter,
                IsUserHandleOwnerOfCredentialIdCallback = (credentialIdUserHandleParams, _) =>
                {
                    var credentialId = PasskeyBase64Url.Encode(credentialIdUserHandleParams.CredentialId);
                    var userHandle = PasskeyBase64Url.Encode(credentialIdUserHandleParams.UserHandle);
                    return Task.FromResult(credential.CredentialId == credentialId && credential.UserHandle == userHandle);
                }
            }, cancellationToken);

            var now = DateTimeOffset.UtcNow;
            await passkeyStore.SaveAsync(credential with
            {
                SignatureCounter = result.SignCount,
                IsBackedUp = result.IsBackedUp,
                UpdatedAtUtc = now,
                LastUsedAtUtc = now
            }, cancellationToken);
            await userStore.SaveAsync(user with
            {
                LastLoginAtUtc = now,
                UpdatedAtUtc = now
            }, cancellationToken);

            memoryCache.Remove($"{AssertionStatePrefix}{realm}:{stateId}");
            return PasskeyLoginResult.Success(user);
        }
        catch (Exception exception)
        {
            logger.LogWarning(exception, "Passkey sign-in failed for local LMS user {UserId}.", user.Id);
            return PasskeyLoginResult.Fail("The passkey could not be verified.");
        }
    }

    private async Task<SecurityUser?> ResolvePrincipalUserAsync(
        ClaimsPrincipal principal,
        CancellationToken cancellationToken)
    {
        var userIdValue = principal.FindFirstValue(ClaimTypes.NameIdentifier);
        return Guid.TryParse(userIdValue, out var userId)
            ? await userStore.GetAsync(userId, cancellationToken)
            : null;
    }

    internal static bool HasFreshStrongMfaSession(ClaimsPrincipal principal)
    {
        if (!principal.HasClaim("amr", "otp") &&
            !principal.HasClaim("amr", "passkey"))
        {
            return false;
        }

        var authTimeValue = principal.FindFirstValue("auth_time");
        return long.TryParse(
                   authTimeValue,
                   System.Globalization.NumberStyles.Integer,
                   System.Globalization.CultureInfo.InvariantCulture,
                   out var authTimeUnix) &&
               DateTimeOffset.UtcNow - DateTimeOffset.FromUnixTimeSeconds(authTimeUnix) <= FreshOtpEnrollmentWindow;
    }

    private static Fido2 BuildFido(HttpRequest request)
    {
        var host = request.Host.Host;
        var origin = $"{request.Scheme}://{request.Host}";
        return new Fido2(new Fido2Configuration
        {
            ServerDomain = host,
            ServerName = "Linux Made Sane",
            Origins = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { origin }
        });
    }

    private static string SerializeCredentialOptions(CredentialCreateOptions credentialOptions) =>
        JsonSerializer.Serialize(credentialOptions, FidoModelSerializerContext.Default.CredentialCreateOptions);

    private static string SerializeAssertionOptions(AssertionOptions assertionOptions) =>
        JsonSerializer.Serialize(assertionOptions, FidoModelSerializerContext.Default.AssertionOptions);

    private static JsonSerializerOptions BuildPasskeyDeserializeOptions() =>
        new(FidoModelSerializerContext.Default.Options)
        {
            TypeInfoResolver = JsonTypeInfoResolver.Combine(
                FidoModelSerializerContext.Default,
                new DefaultJsonTypeInfoResolver())
        };

    private sealed record PasskeyRegistrationState(
        Guid UserId,
        string FriendlyName,
        CredentialCreateOptions Options,
        bool AdministratorEnrollment);

    private sealed record PasskeyAssertionState(AssertionOptions Options);
}

public sealed record PasskeyOperationResult(bool Succeeded, string Message);

public sealed record PasskeyOptionsResult(
    bool Succeeded,
    string? ErrorMessage,
    string? StateId,
    string? OptionsJson)
{
    public static PasskeyOptionsResult Fail(string errorMessage) => new(false, errorMessage, null, null);
}

public sealed record PasskeyLoginResult(
    bool Succeeded,
    string? ErrorMessage,
    SecurityUser? User)
{
    public static PasskeyLoginResult Success(SecurityUser user) => new(true, null, user);
    public static PasskeyLoginResult Fail(string errorMessage) => new(false, errorMessage, null);
}
