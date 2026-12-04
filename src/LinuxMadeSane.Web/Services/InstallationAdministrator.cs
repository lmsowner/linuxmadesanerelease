// Copyright (c) 2026 LMS Developer. All rights reserved.
// Applicable licence and release scope: see LICENSE.md for details.

using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using LinuxMadeSane.Application.Services;
using LinuxMadeSane.Infrastructure.Persistence;
using LinuxMadeSane.Infrastructure.Persistence.Entities;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;

namespace LinuxMadeSane.Web.Services;

public sealed class InstallationAdministrator(IServiceScopeFactory scopes, IDataProtectionProvider protection, TimeProvider clock)
{
    public const string Name = "Installation Administrator";
    public const string SessionClaim = "lms:installation-session";
    private readonly IDataProtector protector = protection.CreateProtector("LMS.InstallationAdministrator.Totp.v1");

    private readonly IDataProtector consoleProtector = protection.CreateProtector("LMS.ConsoleInstall.SetupTotp.v1");
    private const int ConsoleAttemptLimit = 10;

    public async Task<ConsoleSetupCredentials> IssueConsoleSetupAsync(int minutes, CancellationToken ct = default)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<LinuxMadeSaneDbContext>();
        await using var txn = await db.Database.BeginTransactionAsync(ct);
        var admin = await db.InstallationAdministrators.SingleOrDefaultAsync(ct);
        if (admin == null && !await db.SecurityUsers.AnyAsync(ct))
            db.Add(new InstallationAdministratorEntity());
        else if (admin != null && !admin.Retired)
        {
            admin.Salt = admin.CodeHash = "";
            admin.CodeExpires = admin.SessionExpires = 0;
            admin.SessionId = null;
        }

        var row = await db.ConsoleSetupChallenges.SingleOrDefaultAsync(ct);
        if (row == null) db.Add(row = new ConsoleSetupChallengeEntity());
        var raw = RandomNumberGenerator.GetString("ABCDEFGHJKLMNPQRSTUVWXYZ23456789", 8);
        var secret = TotpAuthenticator.GenerateSecret();
        row.Salt = Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
        row.CodeHash = LocalAccessRecoveryService.ComputeCodeHash(row.Salt, raw);
        row.ProtectedSecret = consoleProtector.Protect(secret);
        row.Expires = clock.GetUtcNow().AddMinutes(Math.Clamp(minutes, 5, 240)).ToUnixTimeSeconds();
        row.Attempts = 0;
        row.AuthorizationId = null;
        await AuditAsync(db, "Console setup credentials issued", "Linux console", ct);
        await db.SaveChangesAsync(ct);
        await txn.CommitAsync(ct);
        return new($"{raw[..4]}-{raw[4..]}", secret);
    }

    public async Task<InstallationLoginState?> LoginFormStateAsync(CancellationToken ct = default)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<LinuxMadeSaneDbContext>();
        var now = clock.GetUtcNow().ToUnixTimeSeconds();
        if (await db.ConsoleSetupChallenges.AnyAsync(x => x.ProtectedSecret != null && x.Expires > now && x.Attempts < ConsoleAttemptLimit, ct))
            return new(false, ConsoleSetup: true);
        return await StatusAsync(ct);
    }

    public async Task<ConsoleSetupGrant?> RedeemConsoleSetupAsync(string method, string input, CancellationToken ct)
    {
        if (method is not ("code" or "otp") || input.Length > 64) return null;
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<LinuxMadeSaneDbContext>();
        await using var txn = await db.Database.BeginTransactionAsync(ct);
        var row = await db.ConsoleSetupChallenges.SingleOrDefaultAsync(ct);
        var now = clock.GetUtcNow();
        if (row?.ProtectedSecret == null || row.Expires <= now.ToUnixTimeSeconds() || row.Attempts >= ConsoleAttemptLimit) return null;
        var valid = method == "otp"
            ? input.Length == 6 && input.All(char.IsAsciiDigit) && TotpAuthenticator.MatchStep(consoleProtector.Unprotect(row.ProtectedSecret), input, now) != null
            : CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(row.CodeHash), Encoding.ASCII.GetBytes(
                LocalAccessRecoveryService.ComputeCodeHash(row.Salt, LocalAccessRecoveryService.NormalizeRecoveryCode(input))));
        if (!valid)
        {
            row.Attempts++;
            await AuditAsync(db, "Console setup sign-in rejected", Name, ct);
            await db.SaveChangesAsync(ct);
            await txn.CommitAsync(ct);
            return null;
        }

        var admin = await db.InstallationAdministrators.SingleOrDefaultAsync(ct);
        var bootstrap = admin is { Retired: false };
        var session = Guid.NewGuid().ToString("N");
        var expires = now.Add(bootstrap ? TemporarySetupAuthorizationService.Lifetime : TimeSpan.FromMinutes(10));
        row.ProtectedSecret = null;
        row.CodeHash = row.Salt = "";
        row.Expires = expires.ToUnixTimeSeconds();
        if (bootstrap)
        {
            admin!.SessionId = session;
            admin.SessionExpires = row.Expires;
        }
        else row.AuthorizationId = session;
        await AuditAsync(db, method == "otp" ? "Console setup authenticator accepted" : "Console setup recovery code accepted", "Linux console setup", ct);
        await db.SaveChangesAsync(ct);
        await txn.CommitAsync(ct);
        return new(session, expires, bootstrap, method == "otp");
    }

    public async Task<bool> ValidConsoleRecoveryAsync(string session, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var now = clock.GetUtcNow().ToUnixTimeSeconds();
        return await scope.ServiceProvider.GetRequiredService<LinuxMadeSaneDbContext>().ConsoleSetupChallenges
            .AnyAsync(x => x.AuthorizationId == session && x.Expires > now, ct);
    }

    public async Task<InstallationLoginState?> StatusAsync(CancellationToken ct = default)
    {
        await using var scope = scopes.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<LinuxMadeSaneDbContext>().InstallationAdministrators.AsNoTracking().Where(x => !x.Retired)
            .Select(x => new InstallationLoginState(x.ProtectedTotp != null)).SingleOrDefaultAsync(ct);
    }

    public async Task<bool> ValidSessionAsync(string session, CancellationToken ct = default)
    {
        var now = clock.GetUtcNow().ToUnixTimeSeconds();
        await using var scope = scopes.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<LinuxMadeSaneDbContext>().InstallationAdministrators.AnyAsync(x => !x.Retired && x.SessionId == session && x.SessionExpires > now, ct);
    }

    public async Task PrepareFreshAsync(CancellationToken ct = default)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<LinuxMadeSaneDbContext>();
        await using var txn = await db.Database.BeginTransactionAsync(ct);
        if (await db.InstallationAdministrators.AnyAsync(ct) || await db.SecurityUsers.AnyAsync(ct)) return;
        db.Add(new InstallationAdministratorEntity());
        await AuditAsync(db, "Fresh installation prepared", "Linux console", ct);
        await db.SaveChangesAsync(ct);
        await txn.CommitAsync(ct);
    }

    // SQLite's immediate write transaction serialises CLI issuance, redemption and retirement.
    public async Task<string?> IssueCodeAsync(bool recovery, int minutes, CancellationToken ct = default)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<LinuxMadeSaneDbContext>();
        await using var txn = await db.Database.BeginTransactionAsync(ct);
        var row = await db.InstallationAdministrators.SingleOrDefaultAsync(ct);
        if (row?.Retired == true || (recovery ? row == null : row?.CodeExpires > 0 || await db.SecurityUsers.AnyAsync(ct)))
            return null;
        if (row == null)
        {
            row = new InstallationAdministratorEntity();
            db.Add(row);
        }
        var code = Convert.ToHexString(RandomNumberGenerator.GetBytes(12));
        row.Salt = Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
        row.CodeHash = LocalAccessRecoveryService.ComputeCodeHash(row.Salt, code);
        row.CodeExpires = clock.GetUtcNow().AddMinutes(Math.Clamp(minutes, 5, 240)).ToUnixTimeSeconds();
        row.SessionId = null;
        row.SessionExpires = 0;
        row.Attempts = 0;
        await db.ConsoleSetupChallenges.ExecuteDeleteAsync(ct);
        await AuditAsync(db, recovery ? "Local recovery code issued" : "Installation identity created", "Linux console", ct);
        await db.SaveChangesAsync(ct);
        await txn.CommitAsync(ct);
        return $"{code[..8]}-{code[8..16]}-{code[16..]}";
    }

    public async Task<bool> EnrolAsync(string code, string secret, string otp, bool replace = false, CancellationToken ct = default)
    {
        var now = clock.GetUtcNow();
        var step = TotpAuthenticator.MatchStep(secret, otp, now);
        if (step == null || otp.Length != 6 || !otp.All(char.IsAsciiDigit)) return false;
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<LinuxMadeSaneDbContext>();
        await using var txn = await db.Database.BeginTransactionAsync(ct);
        var row = await db.InstallationAdministrators.SingleOrDefaultAsync(ct);
        if (row == null || (row.ProtectedTotp != null && !replace) || row.Attempts >= 10 || !CodeMatches(row, code, now)) return false;
        row.ProtectedTotp = protector.Protect(secret);
        row.LastTotpStep = step.Value;
        await AuditAsync(db, replace ? "Terminal MFA replaced" : "Terminal MFA verified", "Linux console", ct);
        await db.SaveChangesAsync(ct);
        await txn.CommitAsync(ct);
        return true;
    }

    public async Task<(string Session, DateTimeOffset Expires, bool MfaVerified)?> RedeemAsync(string code, string otp, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<LinuxMadeSaneDbContext>();
        await using var txn = await db.Database.BeginTransactionAsync(ct);
        var row = await db.InstallationAdministrators.SingleOrDefaultAsync(ct);
        var now = clock.GetUtcNow();
        if (row == null || row.Retired || row.CodeHash.Length == 0 || row.CodeExpires <= now.ToUnixTimeSeconds() || row.Attempts >= 10)
            return null;
        var valid = CodeMatches(row, code, now);
        if (valid && row.ProtectedTotp != null)
        {
            var step = otp.Length == 6 && otp.All(char.IsAsciiDigit)
                ? TotpAuthenticator.MatchStep(protector.Unprotect(row.ProtectedTotp), otp, now) : null;
            valid = step > row.LastTotpStep;
            if (valid) row.LastTotpStep = step!.Value;
        }
        if (!valid)
        {
            row.Attempts++;
            await AuditAsync(db, "Sign-in rejected", Name, ct);
            await db.SaveChangesAsync(ct);
            await txn.CommitAsync(ct);
            return null;
        }
        var expires = now.Add(TemporarySetupAuthorizationService.Lifetime);
        var session = Guid.NewGuid().ToString("N");
        row.SessionId = session;
        row.SessionExpires = expires.ToUnixTimeSeconds();
        row.Salt = row.CodeHash = "";
        await AuditAsync(db, "Signed in", Name, ct);
        await db.SaveChangesAsync(ct);
        await txn.CommitAsync(ct);
        return (session, expires, row.ProtectedTotp != null);
    }

    public async Task EndSessionAsync(string session, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<LinuxMadeSaneDbContext>();
        await db.InstallationAdministrators.Where(x => x.SessionId == session)
            .ExecuteUpdateAsync(update => update.SetProperty(x => x.SessionId, (string?)null).SetProperty(x => x.SessionExpires, 0), ct);
    }

    public async Task<bool> RetireAsync(ClaimsPrincipal principal, CancellationToken ct)
    {
        if (principal.Identity?.IsAuthenticated != true || principal.HasClaim(c => c.Type == SessionClaim) ||
            !(principal.HasClaim("amr", "otp") || principal.HasClaim("amr", "passkey")) ||
            !Guid.TryParse(principal.FindFirstValue(ClaimTypes.NameIdentifier), out var id)) return false;
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<LinuxMadeSaneDbContext>();
        await using var txn = await db.Database.BeginTransactionAsync(ct);
        var user = await db.SecurityUsers.AsNoTracking().SingleOrDefaultAsync(x => x.Id == id && x.IsEnabled, ct);
        if (user?.LastLoginAtUtc == null || (string.IsNullOrEmpty(user.OtpSecretReference) &&
            !await db.SecurityPasskeyCredentials.AnyAsync(x => x.UserId == id, ct))) return false;
        var row = await db.InstallationAdministrators.SingleOrDefaultAsync(ct);
        if (row == null || row.Retired) return false;
        row.Retired = true;
        row.ProtectedTotp = row.SessionId = null;
        row.Salt = row.CodeHash = "";
        row.SessionExpires = row.CodeExpires = 0;
        row.LastTotpStep = -1;
        await db.ConsoleSetupChallenges.ExecuteDeleteAsync(ct);
        await AuditAsync(db, "Installation Administrator retired", user.Email, ct);
        await db.SaveChangesAsync(ct);
        await txn.CommitAsync(ct);
        return true;
    }

    private static bool CodeMatches(InstallationAdministratorEntity row, string code, DateTimeOffset now)
    {
        if (row.Retired || row.CodeExpires <= now.ToUnixTimeSeconds() || row.CodeHash.Length == 0 || code.Length > 64) return false;
        var hash = LocalAccessRecoveryService.ComputeCodeHash(row.Salt, LocalAccessRecoveryService.NormalizeRecoveryCode(code));
        return CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(hash), Encoding.ASCII.GetBytes(row.CodeHash));
    }

    private Task AuditAsync(LinuxMadeSaneDbContext db, string action, string actor, CancellationToken ct) =>
        db.Database.ExecuteSqlInterpolatedAsync(
            $"INSERT INTO installation_security_audit (AtUtc, Event, Actor) VALUES ({clock.GetUtcNow().ToUnixTimeSeconds()}, {action}, {actor})", ct);
}

public sealed record InstallationLoginState(bool RequiresMfa, bool ConsoleSetup = false);
public sealed record ConsoleSetupCredentials(string Code, string Secret);
public sealed record ConsoleSetupGrant(string Session, DateTimeOffset Expires, bool Bootstrap, bool MfaVerified);
