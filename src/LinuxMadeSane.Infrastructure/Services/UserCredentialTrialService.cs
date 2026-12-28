// Copyright (c) 2026 LMS Developer. All rights reserved.
// Applicable licence and release scope: see LICENSE.md for details.
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using LinuxMadeSane.Application.Contracts.Shares;
using LinuxMadeSane.Application.Interfaces;
using LinuxMadeSane.Core.Abstractions;
using LinuxMadeSane.Core.Enums;
using LinuxMadeSane.Core.Models.RdpOptimizer;
using LinuxMadeSane.Core.Models.Shares;
using LinuxMadeSane.Infrastructure.Persistence;
using LinuxMadeSane.Infrastructure.Persistence.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace LinuxMadeSane.Infrastructure.Services;

public sealed class UserCredentialTrialService(IServiceScopeFactory scopes, SshAdminStorageSettings storage,
    TimeProvider clock, ILogger<UserCredentialTrialService> logger) : BackgroundService, IUserCredentialTrialService
{
    internal static SemaphoreSlim ConfigurationGate { get; } = new(1, 1);
    private readonly SemaphoreSlim gate = new(1, 1);
    private Recovery? active;
    private bool startupRecoveryPending;
    private string RecoveryPath => Path.Combine(storage.DirectoryPath, "pending-user-credentials-trial.json");
    internal static readonly TimeSpan TrialDuration = TimeSpan.FromMinutes(2);

    public override async Task StartAsync(CancellationToken token)
    {
        if (File.Exists(RecoveryPath))
        {
            try
            {
                startupRecoveryPending = true;
                active = JsonSerializer.Deserialize<Recovery>(await File.ReadAllTextAsync(RecoveryPath, token))
                    ?? throw new InvalidOperationException("The pending user credential recovery record is invalid.");
                if (active.SnapshotReady) await RestoreAsync(active, token);
                else
                {
                    using var scope = scopes.CreateScope();
                    await ControlAsync(scope, "discard", active, null, token);
                    File.Delete(RecoveryPath);
                    active = null;
                    startupRecoveryPending = false;
                }
            }
            catch (Exception ex) { logger.LogError(ex, "User credential recovery remains pending; new trials are blocked"); }
        }
        await base.StartAsync(token);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(5), clock, stoppingToken);
                await gate.WaitAsync(stoppingToken);
                try { if (active is not null && (startupRecoveryPending || clock.GetUtcNow() >= active.Trial.ExpiresAtUtc)) await RestoreAsync(active, stoppingToken); }
                finally { gate.Release(); }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception ex) { logger.LogError(ex, "Could not restore the pending user login trial; recovery will retry"); }
        }
    }

    public override async Task StopAsync(CancellationToken token)
    {
        await base.StopAsync(token);
        await gate.WaitAsync(CancellationToken.None);
        try { if (active is not null) await RestoreAsync(active, CancellationToken.None); }
        catch (Exception ex) { logger.LogError(ex, "User login watchdog remains armed after LMS shutdown"); }
        finally { gate.Release(); }
    }

    public async Task<UserCredentialTrial?> GetActiveTrialAsync(CancellationToken token = default)
    {
        await gate.WaitAsync(token);
        try
        {
            if (active is not null && (startupRecoveryPending || clock.GetUtcNow() >= active.Trial.ExpiresAtUtc)) await RestoreAsync(active, token);
            return active?.Trial;
        }
        finally { gate.Release(); }
    }

    public async Task<UserCredentialTrial> StartTrialAsync(Guid userId, LocalUserAccessEditor? editor, string? newPassword = null, CancellationToken cancellationToken = default)
    {
        await gate.WaitAsync(cancellationToken);
        var configurationGateHeld = false;
        try
        {
            await ConfigurationGate.WaitAsync(cancellationToken);
            configurationGateHeld = true;
            if (active is not null) throw new InvalidOperationException($"Finish or revert the active login test for {active.Trial.UserName} first.");
            if (File.Exists(RecoveryPath))
                throw new InvalidOperationException("Previous user credential recovery is still pending. Resolve it before starting another login test.");
            if (File.Exists(Path.Combine(storage.DirectoryPath, "pending-ssh-hardening-trial.json")))
                throw new InvalidOperationException("Finish the SSH server settings trial before testing user credentials.");
            using var scope = scopes.CreateScope();
            var data = scope.ServiceProvider.GetRequiredService<ILinuxShareModuleDataService>();
            var user = await data.GetUserAsync(userId, cancellationToken) ?? throw new InvalidOperationException("The Linux user no longer exists.");
            if (editor is not null && editor.UserName != user.UserName) throw new InvalidOperationException("The credentials must belong to the selected Linux user.");
            if (editor is null && string.IsNullOrWhiteSpace(newPassword)) throw new InvalidOperationException("No credential change was supplied.");
            if (newPassword is not null && (newPassword.Length < 14 || newPassword.Contains('\n') || newPassword.Contains('\r')))
                throw new InvalidOperationException("Choose a password with at least 14 characters and no line breaks.");
            var old = await data.GetUserAccessPolicyAsync(user.UserName, cancellationToken);
            const string managedKeys = "/etc/ssh/linuxmadesane/local-users/authorized_keys/%u";
            var keyFiles = managedKeys;
            if (editor?.AppendKeys == true && editor.SshAuthenticationMode != RemoteAccessSshAuthenticationMode.Password)
            {
                var before = await ReadEffectiveAsync(scope, user.UserName, cancellationToken);
                if (before.GetValueOrDefault("pubkeyauthentication") == "yes")
                {
                    var sources = (before.GetValueOrDefault("authorizedkeysfile") ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries);
                    if (sources.Any(path => !Regex.IsMatch(path, @"^[a-zA-Z0-9%_./-]+$")))
                        throw new InvalidOperationException("This account uses a custom SSH key path. Its key configuration has been preserved.");
                    keyFiles = string.Join(' ', sources.Prepend(managedKeys).Where(path => path != "none").Distinct(StringComparer.Ordinal));
                }
            }
            if (editor is not null)
            {
                if (!Enum.IsDefined(editor.SshAuthenticationMode)) throw new InvalidOperationException("Select a supported SSH login mode.");
                var keys = editor.AuthorizedKeyEntries.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                    .Where(line => !line.StartsWith('#')).ToArray();
                if (editor.SshAuthenticationMode is RemoteAccessSshAuthenticationMode.KeyOnly or RemoteAccessSshAuthenticationMode.PasswordAndKey && keys.Length == 0 && !editor.AppendKeys)
                    throw new InvalidOperationException("Import a public key before testing a key-based login mode.");
                if (keys.Any(line => !LocalSshAdminService.TryParseAuthorizedKey(line, out _)))
                    throw new InvalidOperationException("Import valid OpenSSH public key lines. Never paste a private key.");
                foreach (var key in keys)
                    await RunAsync(scope, new LinuxCommandRequest("ssh-keygen", ["-l", "-E", "sha256", "-f", "/dev/stdin"], false,
                        TimeSpan.FromSeconds(10), "Validate the imported public key") { StandardInputBytes = Encoding.UTF8.GetBytes(key + "\n") }, cancellationToken);
            }
            var entries = editor?.AuthorizedKeyEntries.Trim();
            var desired = editor is null ? old : new LocalUserAccessPolicy(user.UserName, true, editor.SshAuthenticationMode,
                entries!, clock.GetUtcNow(), old?.PasswordChangedAtUtc);
            if (newPassword is not null)
            {
                var passwordAllowed = editor is not null
                    ? editor.SshAuthenticationMode != RemoteAccessSshAuthenticationMode.KeyOnly
                    : (await ReadEffectiveAsync(scope, user.UserName, cancellationToken)).GetValueOrDefault("passwordauthentication") == "yes";
                if (!passwordAllowed)
                    throw new InvalidOperationException("This user does not accept SSH passwords. Test a password-capable SSH login mode first. The password has not changed.");
                desired = (desired ?? new LocalUserAccessPolicy(user.UserName, false, RemoteAccessSshAuthenticationMode.Password, "", clock.GetUtcNow(), null))
                    with { PasswordChangedAtUtc = clock.GetUtcNow() };
            }
            var now = clock.GetUtcNow();
            var trial = new UserCredentialTrial(Guid.NewGuid(), userId, user.UserName, now, now.Add(TrialDuration), newPassword is not null) { ProposedMode = editor?.SshAuthenticationMode, ProposedPublicKeys = entries };
            var recovery = new Recovery(trial, old, desired, editor is not null, false) { KeyFiles = keyFiles };
            Directory.CreateDirectory(storage.DirectoryPath);
            await using (var stream = new FileStream(RecoveryPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                await JsonSerializer.SerializeAsync(stream, recovery, cancellationToken: cancellationToken);
            active = recovery;
            var liveChangesStarted = false;
            try
            {
                var snapshot = await ControlAsync(scope, "snapshot", recovery, new { readKeys = editor?.AppendKeys == true, changesPassword = trial.ChangesPassword,
                    seconds = (int)TrialDuration.TotalSeconds, expires = trial.ExpiresAtUtc.ToUnixTimeMilliseconds() / 1000d, rollbackScript = UserCredentialRecoveryScripts.Rollback }, cancellationToken);
                var previousEntries = "";
                if (editor?.AppendKeys == true)
                {
                    previousEntries = Encoding.UTF8.GetString(Convert.FromBase64String(snapshot.StandardOutput.Trim()));
                    entries = AppendEntries(previousEntries, editor.AuthorizedKeyEntries);
                    if (editor.SshAuthenticationMode is RemoteAccessSshAuthenticationMode.KeyOnly or RemoteAccessSshAuthenticationMode.PasswordAndKey &&
                        !entries.Split('\n').Any(line => LocalSshAdminService.TryParseAuthorizedKey(line, out _)))
                        throw new InvalidOperationException("Add a public key for this login mode.");
                    desired = desired! with { AuthorizedKeyEntries = entries };
                    trial = trial with { ProposedPublicKeys = entries };
                }
                recovery = recovery with { SnapshotReady = true, Desired = desired, Trial = trial };
                await PersistAsync(recovery, cancellationToken);
                active = recovery;
                liveChangesStarted = true;
                Dictionary<string, string>? effectivePolicy = null;
                if (editor is not null)
                {
                    await ControlAsync(scope, "apply", recovery, new {
                        configuration = LocalUserAccessSystemService.BuildSshdConfig([desired!]).Replace("AuthorizedKeysFile " + managedKeys, "AuthorizedKeysFile " + keyFiles, StringComparison.Ordinal) + "\nMatch all\n",
                        appendKeys = editor.AppendKeys, previousEntries, publicKeys = desired!.AuthorizedKeyEntries + "\n" }, cancellationToken);
                    effectivePolicy = await ReadEffectiveAsync(scope, user.UserName, cancellationToken);
                    RequireEffectiveMode(effectivePolicy, desired!, keyFiles);
                }
                if (newPassword is not null)
                    await ControlAsync(scope, "password", recovery, new { password = newPassword }, cancellationToken);
                // Ignore journal entries recorded before all proposed credentials were installed.
                effectivePolicy ??= await ReadEffectiveAsync(scope, user.UserName, cancellationToken);
                recovery = recovery with { Trial = trial with { StartedAtUtc = clock.GetUtcNow(),
                    SshPort = int.TryParse(effectivePolicy.GetValueOrDefault("port"), out var port) ? port : null } };
                await PersistAsync(recovery, cancellationToken);
                active = recovery;
                return recovery.Trial;
            }
            catch
            {
                if (liveChangesStarted) await RestoreAsync(recovery, CancellationToken.None);
                else
                {
                    await ControlAsync(scope, "discard", recovery, null, CancellationToken.None);
                    File.Delete(RecoveryPath);
                    active = null;
                    startupRecoveryPending = false;
                }
                throw;
            }
        }
        finally { if (configurationGateHeld) ConfigurationGate.Release(); gate.Release(); }
    }

    // An administrator may save another account's credentials without possessing its
    // private key or password. Use the same privileged apply/readback/rollback path,
    // but do not require a journal login for this explicit save action.
    public async Task SaveCredentialsAsync(Guid userId, LocalUserAccessEditor editor, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(editor);
        var trial = await StartTrialAsync(userId, editor, cancellationToken: cancellationToken);
        await gate.WaitAsync(CancellationToken.None);
        try
        {
            var recovery = RequireTrial(trial.Id);
            using var scope = scopes.CreateScope();
            try
            {
                RequireEffectiveMode(await ReadEffectiveAsync(scope, recovery.Trial.UserName, cancellationToken), recovery.Desired!, recovery.KeyFiles);
                await KeepAsync(scope, recovery, cancellationToken);
            }
            catch
            {
                await RestoreAsync(recovery, CancellationToken.None);
                throw;
            }
        }
        finally { gate.Release(); }
    }

    private async Task KeepAsync(IServiceScope scope, Recovery recovery, CancellationToken token)
    {
        await ControlAsync(scope, "keep", recovery, null, token);
        await SavePolicyAsync(scope, recovery.Trial.UserName, recovery.Desired, token);
        File.Delete(RecoveryPath);
        active = null;
        startupRecoveryPending = false;
        await DiscardAsync(scope, recovery);
    }

    public Task ConfirmAsync(Guid trialId, CancellationToken token = default) =>
        ConfirmCoreAsync(trialId, null, token);

    public Task ConfirmPublicKeyAsync(Guid trialId, string publicKey, CancellationToken token = default) =>
        ConfirmCoreAsync(trialId, publicKey ?? string.Empty, token);

    private async Task ConfirmCoreAsync(Guid trialId, string? publicKey, CancellationToken token)
    {
        await gate.WaitAsync(token);
        try
        {
            var recovery = RequireTrial(trialId);
            if (clock.GetUtcNow() >= recovery.Trial.ExpiresAtUtc)
            {
                await RestoreAsync(recovery, token);
                throw new InvalidOperationException("The login test expired. Previous credentials and SSH settings were restored.");
            }
            // Use one login record for the exact key, trial window, user and effective source
            // address. Rebuilding the SSH overview here also inspected every other account.
            string? fingerprint = null;
            if (publicKey != null)
            {
                if (recovery.Trial.ChangesPassword || recovery.Trial.ProposedMode is not
                        (RemoteAccessSshAuthenticationMode.KeyOnly or RemoteAccessSshAuthenticationMode.PasswordOrKey) ||
                    !(recovery.Trial.ProposedPublicKeys ?? "").Split('\n').Contains(publicKey.Trim(), StringComparer.Ordinal) ||
                    !LocalSshAdminService.TryParseAuthorizedKey(publicKey, out var key))
                    throw new InvalidOperationException("The key does not match this login test. Retry from Hosts.");
                fingerprint = key.FingerprintSha256;
            }
            using var scope = scopes.CreateScope();
            var sourceAddress = await ReadLoginAddressAsync(scope, recovery, fingerprint, token);
            // sshd may have accepted the key just before journald makes its record visible.
            // Retry the read only. Never replay the login or apply the proposed settings twice.
            if (sourceAddress is null && fingerprint != null && clock.GetUtcNow() < recovery.Trial.ExpiresAtUtc)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(300), token);
                sourceAddress = await ReadLoginAddressAsync(scope, recovery, fingerprint, token);
            }
            if (sourceAddress is null && fingerprint != null)
                throw new InvalidOperationException("The target SSH log did not confirm a fresh login with the proposed key. The key was not saved.");
            if (sourceAddress is null)
                throw new InvalidOperationException("No fresh successful login with the proposed method is visible yet. Open a new SSH connection from your device, then check again, or revert.");
            if (recovery.ChangesPolicy)
                RequireEffectiveMode(await ReadEffectiveAsync(scope, recovery.Trial.UserName, token, sourceAddress), recovery.Desired!, recovery.KeyFiles);
            try
            {
                token.ThrowIfCancellationRequested();
                if (clock.GetUtcNow() >= recovery.Trial.ExpiresAtUtc)
                    throw new InvalidOperationException("The login test expired during verification. Start a new test.");
                await KeepAsync(scope, recovery, token);
            }
            catch
            {
                await RestoreAsync(recovery, CancellationToken.None);
                throw;
            }
        }
        finally { gate.Release(); }
    }

    public async Task RevertAsync(Guid trialId, CancellationToken token = default)
    {
        await gate.WaitAsync(token);
        try { await RestoreAsync(RequireTrial(trialId), token); }
        finally { gate.Release(); }
    }

    private Recovery RequireTrial(Guid id) => active?.Trial.Id == id ? active : throw new InvalidOperationException("This login test is no longer active. Its previous settings may already have been restored.");

    private async Task RestoreAsync(Recovery recovery, CancellationToken token)
    {
        using var scope = scopes.CreateScope();
        await ControlAsync(scope, "restore", recovery, null, token);
        await SavePolicyAsync(scope, recovery.Trial.UserName, recovery.Original, token);
        File.Delete(RecoveryPath);
        active = null;
        startupRecoveryPending = false;
        await DiscardAsync(scope, recovery);
    }

    private async Task DiscardAsync(IServiceScope scope, Recovery recovery)
    {
        try { await ControlAsync(scope, "discard", recovery, null, CancellationToken.None); }
        catch (Exception ex) { logger.LogWarning(ex, "Protected credential backup cleanup failed for trial {TrialId}", recovery.Trial.Id); }
    }

    private static async Task SavePolicyAsync(IServiceScope scope, string user, LocalUserAccessPolicy? policy, CancellationToken token)
    {
        var db = scope.ServiceProvider.GetRequiredService<LinuxMadeSaneDbContext>();
        var entity = await db.LocalUserAccessPolicies.SingleOrDefaultAsync(p => p.UserName == user, token);
        if (policy is null) { if (entity is not null) db.Remove(entity); }
        else
        {
            if (entity is null) { entity = new LocalUserAccessPolicyEntity { UserName = user }; db.Add(entity); }
            entity.IsManagedPolicy = policy.IsManagedPolicy;
            entity.SshAuthenticationMode = (int)policy.SshAuthenticationMode;
            entity.AuthorizedKeyEntries = policy.AuthorizedKeyEntries;
            entity.UpdatedAtUtc = policy.UpdatedAtUtc;
            entity.PasswordChangedAtUtc = policy.PasswordChangedAtUtc;
        }
        await db.SaveChangesAsync(token);
    }

    private async Task PersistAsync(Recovery recovery, CancellationToken token)
    {
        await File.WriteAllTextAsync(RecoveryPath + ".tmp", JsonSerializer.Serialize(recovery), token);
        File.Move(RecoveryPath + ".tmp", RecoveryPath, true);
    }

    private static Task<LinuxCommandResult> ControlAsync(IServiceScope scope, string operation, Recovery recovery, object? payload, CancellationToken token) =>
        RunAsync(scope, new LinuxCommandRequest("python3",
            ["-c", UserCredentialRecoveryScripts.Control, operation, recovery.Trial.Id.ToString("N"), recovery.Trial.UserName], true,
            TimeSpan.FromSeconds(30), $"{operation} protected recovery for user login trial")
            { StandardInputBytes = payload is null ? null : JsonSerializer.SerializeToUtf8Bytes(payload) }, token);

    private static async Task<LinuxCommandResult> RunAsync(IServiceScope scope, LinuxCommandRequest request, CancellationToken token)
    {
        var result = await scope.ServiceProvider.GetRequiredService<ILinuxCommandRunner>().RunAsync(request, false, token);
        if (result.ExitCode != 0) throw new InvalidOperationException($"{request.Description} failed: {result.StandardError.Trim()}");
        return result;
    }

    private static async Task<Dictionary<string,string>> ReadEffectiveAsync(IServiceScope scope, string user, CancellationToken token, string sourceAddress = "127.0.0.1")
    {
        var result = await RunAsync(scope, new LinuxCommandRequest("/usr/sbin/sshd", ["-T", "-C", $"user={user},host={sourceAddress},addr={sourceAddress}"], true,
            TimeSpan.FromSeconds(15), "Check effective SSH login policy"), token);
        return result.StandardOutput.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(line => line.Trim().Split(' ', 2))
            .Where(parts => parts.Length == 2).GroupBy(parts => parts[0]).ToDictionary(group => group.Key, group => group.First()[1]);
    }

    internal static void RequireEffectiveMode(IReadOnlyDictionary<string,string> effective, LocalUserAccessPolicy policy, string keyFiles = "/etc/ssh/linuxmadesane/local-users/authorized_keys/%u")
    {
        var mode = policy.SshAuthenticationMode;
        var expected = mode switch
        {
            RemoteAccessSshAuthenticationMode.PasswordOrKey => "publickey password keyboard-interactive",
            RemoteAccessSshAuthenticationMode.PasswordAndKey => "publickey,password publickey,keyboard-interactive",
            RemoteAccessSshAuthenticationMode.KeyOnly => "publickey",
            _ => "password keyboard-interactive"
        };
        if (effective.GetValueOrDefault("passwordauthentication") != (mode == RemoteAccessSshAuthenticationMode.KeyOnly ? "no" : "yes") ||
            effective.GetValueOrDefault("pubkeyauthentication") != (mode == RemoteAccessSshAuthenticationMode.Password ? "no" : "yes") ||
            effective.GetValueOrDefault("kbdinteractiveauthentication") != (mode == RemoteAccessSshAuthenticationMode.KeyOnly ? "no" : "yes") ||
            (expected is not null && effective.GetValueOrDefault("authenticationmethods") != expected))
            throw new InvalidOperationException("SSH did not activate the selected login mode. Another SSH server or per-user rule overrides it, so this change cannot be kept. Review the SSH server rules.");
        if (mode != RemoteAccessSshAuthenticationMode.Password && effective.GetValueOrDefault("authorizedkeysfile") != keyFiles)
            throw new InvalidOperationException("SSH is using another authorized-keys location. The proposed keys cannot be safely tested with this rule.");
    }

    // Unit-filtered queries can walk a large archive even for a seconds-old login.
    // Seek by time, read forwards and validate the trusted journal fields below.
    // Keep the deadline inside sudo so a timed-out caller cannot strand a reader.
    internal static LinuxCommandRequest LoginWindow(UserCredentialTrial trial) => new("/usr/bin/timeout",
        ["--kill-after=1s", "3s", "/usr/bin/journalctl", "--system", "--no-pager", "--output=json",
         "--output-fields=_UID,_COMM,_SYSTEMD_UNIT,MESSAGE,__REALTIME_TIMESTAMP",
         FormattableString.Invariant($"--since=@{trial.StartedAtUtc.ToUnixTimeSeconds()}"),
         FormattableString.Invariant($"--until=@{trial.ExpiresAtUtc.ToUnixTimeSeconds() + 1}"),
         "--lines=+4096", "--grep=^Accepted "], true, TimeSpan.FromSeconds(6), "Check the recent SSH login")
        { OutputTailCharacters = 1024 * 1024 };

    private static async Task<string?> ReadLoginAddressAsync(IServiceScope scope, Recovery recovery,
        string? fingerprint, CancellationToken token)
    {
        var result = await scope.ServiceProvider.GetRequiredService<ILinuxCommandRunner>()
            .RunAsync(LoginWindow(recovery.Trial), false, token);
        token.ThrowIfCancellationRequested();
        // journalctl --grep also exits 1 when no record has arrived yet.
        if (result.ExitCode == 1 && string.IsNullOrWhiteSpace(result.StandardOutput) && string.IsNullOrWhiteSpace(result.StandardError))
            return null;
        if (result.ExitCode != 0)
            throw new InvalidOperationException(fingerprint != null
                ? "The target could not read its SSH log to confirm the new key. The key was not saved."
                : "LMS could not read the SSH log. Check again before the login test expires or revert the change.");
        return FindMatchingLoginAddress(result.StandardOutput, recovery, fingerprint);
    }

    internal static bool HasMatchingLogin(string journal, Recovery recovery) => FindMatchingLoginAddress(journal, recovery) is not null;

    internal static string? FindMatchingLoginAddress(string journal, Recovery recovery, string? fingerprint = null)
    {
        var user = Regex.Escape(recovery.Trial.UserName);
        var method = recovery.Trial.ChangesPassword || recovery.Desired?.SshAuthenticationMode is RemoteAccessSshAuthenticationMode.Password or RemoteAccessSshAuthenticationMode.PasswordAndKey
            ? "(?:password|keyboard-interactive(?:/pam)?)"
            : recovery.Desired?.SshAuthenticationMode == RemoteAccessSshAuthenticationMode.KeyOnly ? "publickey" : "(?:publickey|password|keyboard-interactive(?:/pam)?)";
        foreach (var line in journal.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            try
            {
                using var entry = JsonDocument.Parse(line);
                var row = entry.RootElement;
                if (!row.TryGetProperty("_UID", out var uid) || uid.GetString() != "0" ||
                    !row.TryGetProperty("_SYSTEMD_UNIT", out var unit) || unit.GetString() is not ("ssh.service" or "sshd.service") ||
                    !row.TryGetProperty("_COMM", out var comm) || comm.GetString() is not ("sshd" or "sshd-session" or "sshd-auth") ||
                    !row.TryGetProperty("__REALTIME_TIMESTAMP", out var timestamp) ||
                    !long.TryParse(timestamp.GetString(), out var microseconds) ||
                    microseconds <= (recovery.Trial.StartedAtUtc.UtcTicks - DateTimeOffset.UnixEpoch.UtcTicks) / 10 ||
                    microseconds >= (recovery.Trial.ExpiresAtUtc.UtcTicks - DateTimeOffset.UnixEpoch.UtcTicks) / 10) continue;
                var message = entry.RootElement.GetProperty("MESSAGE").GetString() ?? string.Empty;
                if (fingerprint != null && (!message.StartsWith("Accepted publickey ", StringComparison.Ordinal) ||
                    !message.Split(' ', StringSplitOptions.RemoveEmptyEntries).Contains(fingerprint, StringComparer.Ordinal))) continue;
                var match = Regex.Match(message, $@"^Accepted {method} for {user} from (?<address>\S+) port \d+", RegexOptions.CultureInvariant);
                if (match.Success && System.Net.IPAddress.TryParse(match.Groups["address"].Value, out _))
                    return match.Groups["address"].Value;
            }
            catch (Exception ex) when (ex is JsonException or InvalidOperationException or KeyNotFoundException) { }
        }
        return null;
    }

    internal sealed record Recovery(UserCredentialTrial Trial, LocalUserAccessPolicy? Original, LocalUserAccessPolicy? Desired, bool ChangesPolicy, bool SnapshotReady = false)
    {
        public string KeyFiles { get; init; } = "/etc/ssh/linuxmadesane/local-users/authorized_keys/%u";
    }

    internal static string AppendEntries(string? existing, string additions)
    {
        var lines = (existing ?? "").Split('\n', StringSplitOptions.RemoveEmptyEntries).ToList();
        var seen = lines.Select(line => line.Trim()).ToHashSet(StringComparer.Ordinal);
        var fingerprints = lines.Select(line => LocalSshAdminService.TryParseAuthorizedKey(line, out var key) ? key.FingerprintSha256 : null)
            .Where(value => value is not null).ToHashSet(StringComparer.Ordinal);
        foreach (var line in additions.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            if (!seen.Add(line)) continue;
            if (LocalSshAdminService.TryParseAuthorizedKey(line, out var key) && !fingerprints.Add(key.FingerprintSha256)) continue;
            lines.Add(line);
        }
        return string.Join('\n', lines);
    }
}
