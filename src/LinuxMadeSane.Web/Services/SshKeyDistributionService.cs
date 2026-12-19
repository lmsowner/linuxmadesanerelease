// Copyright (c) 2026 LMS Developer. All rights reserved.
// Applicable licence and release scope: see LICENSE.md for details.

// Copyright (c) 2026 LMS Developer. All rights reserved.
using LinuxMadeSane.Application.Interfaces;
using LinuxMadeSane.Core.Abstractions;
using LinuxMadeSane.Core.Enums;
using LinuxMadeSane.Core.Models;
using LinuxMadeSane.Core.Models.Ai;

namespace LinuxMadeSane.Web.Services;

public sealed record SshDeploymentSource(Guid? CredentialId, string? LinuxUser, string? Fingerprint);
public sealed record SshDeploymentLogin(Guid? ProfileId, string Username, string Label);
public sealed record SshDeploymentHost(Guid Id, string Name, string Hostname, int Port, IReadOnlyList<SshDeploymentLogin> Logins);

public sealed class SshKeyDistributionService(IManagedHostStore hosts, ISavedCredentialAccessContext access,
    ISavedConnectionCredentialService vault, IUserManagedHostCredentialProfileService profiles,
    ISshAdminService sshAdmin, IManagedHostPublicKeyInstaller installer)
{
    private async Task<Guid> Actor(CancellationToken token) => await access.GetAuthenticatedUserIdAsync(token)
        ?? throw new UnauthorizedAccessException("Sign in as an LMS administrator to deploy a key.");

    private static bool Eligible(ManagedHost host) => !AiLocalMachine.IsLocalMachine(host.Id)
        && !AiLocalMachine.IsLoopbackHostname(host.Hostname) && ManagedHostCapabilities.SupportsTerminal(host)
        && ManagedHostCapabilities.IsLinuxPlatform(host);

    private static bool HasHostLogin(ManagedHost host) => !string.IsNullOrWhiteSpace(host.Username)
        && (!string.IsNullOrEmpty(host.PrivateKeySecretReference) || !string.IsNullOrEmpty(host.PasswordSecretReference));

    public async Task<IReadOnlyList<SshDeploymentHost>> DestinationsAsync(CancellationToken token)
    {
        var actor = await Actor(token);
        var result = new List<SshDeploymentHost>();
        foreach (var host in (await hosts.ListAsync(token)).Where(Eligible).OrderBy(h => h.Name, StringComparer.OrdinalIgnoreCase))
        {
            var logins = new List<SshDeploymentLogin>();
            if (HasHostLogin(host)) logins.Add(new(null, host.Username, $"{host.Username} · host login"));
            foreach (var profile in await profiles.ListAsync(actor, host.Id, token))
                if (!string.IsNullOrWhiteSpace(profile.Username) && (profile.HasStoredPassword || profile.HasStoredPrivateKey))
                    logins.Add(new(profile.Id, profile.Username, $"{profile.Username} · {profile.Name}"));
            result.Add(new(host.Id, host.Name, host.Hostname, host.Port, logins));
        }
        return result;
    }

    public async Task<string> PublicKeyAsync(SshDeploymentSource source, CancellationToken token)
    {
        var actor = await Actor(token);
        string? key;
        if (source.CredentialId is Guid id)
            key = (await vault.ListAsync(actor, token)).SingleOrDefault(c => c.Id == id)?.PublicKey;
        else
            key = (await sshAdmin.GetOverviewAsync(token)).Users.SingleOrDefault(u => u.UserName == source.LinuxUser)?
                .AuthorizedKeys.SingleOrDefault(k => k.FingerprintSha256 == source.Fingerprint)?.AuthorizedKeyEntry;
        return string.IsNullOrWhiteSpace(key) ? throw new InvalidOperationException("This public key is no longer available.") : key;
    }

    public async Task<string> InstallAsync(string publicKey, SshDeploymentHost destination, SshDeploymentLogin login, CancellationToken token)
    {
        var actor = await Actor(token);
        var host = await hosts.GetAsync(destination.Id, token);
        if (host is null || !Eligible(host)) return "Server is no longer registered for SSH.";
        if (host.Hostname != destination.Hostname || host.Port != destination.Port) return "Server address changed. Reopen the dialog.";
        CommandExecutionResult result;
        if (login.ProfileId is Guid id)
        {
            var profile = await profiles.ResolveAsync(actor, host.Id, id, token);
            if (profile is null || profile.Username != login.Username) return "Saved login changed. Reopen the dialog.";
            var secrets = new ManagedHostConnectionSecrets(profile.Password, profile.PrivateKey, profile.PrivateKeyPassphrase);
            result = await installer.InstallForLoginAsync(host, publicKey, profile.Username, secrets, token);
        }
        else
        {
            if (!HasHostLogin(host) || host.Username != login.Username) return "Host login changed. Reopen the dialog.";
            result = await installer.InstallForLoginAsync(host, publicKey, host.Username, null, token);
        }
        if (!result.IsSuccess) return "Failed. Check the SSH login and access to authorized_keys.";
        return result.StandardOutput.TrimEnd().Split('\n')[^1].Trim() switch
        {
            "LMS public key already installed" => "Already installed",
            "LMS public key installed" => "Installed",
            "LMS destination is not Linux" => "Skipped. The destination is not running Linux.",
            _ => "Could not verify installation."
        };
    }
}
