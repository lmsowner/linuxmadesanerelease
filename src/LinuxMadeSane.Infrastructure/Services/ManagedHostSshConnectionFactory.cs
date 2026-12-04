// Copyright (c) 2026 LMS Developer. All rights reserved.
// Applicable licence and release scope: see LICENSE.md for details.

using LinuxMadeSane.Core.Enums;
using LinuxMadeSane.Core.Models;
using Microsoft.Extensions.DependencyInjection;
using Renci.SshNet;
using LinuxMadeSane.Infrastructure.Services.SshForwards;

namespace LinuxMadeSane.Infrastructure.Services;

public sealed class ManagedHostSshConnectionFactory(IServiceScopeFactory scopeFactory)
{
    public async Task<ManagedHostSshCredentials> ResolveStoredCredentialsAsync(
        ManagedHost host,
        CancellationToken cancellationToken = default) =>
        await ResolveCredentialsAsync(host, ManagedHostSshCredentialRequest.Stored, cancellationToken);

    internal async Task<ManagedHostSshCredentials> ResolveCredentialsAsync(
        ManagedHost host,
        ManagedHostSshCredentialRequest request,
        CancellationToken cancellationToken = default)
    {
        ManagedHostSshCredentials? stored = null;
        string? storedFailureMessage = null;

        if (request.PreferStoredCredentials)
        {
            using var scope = scopeFactory.CreateScope();
            var credentialResolver = scope.ServiceProvider.GetRequiredService<ManagedHostSshCredentialResolver>();
            var resolution = await credentialResolver.TryResolveAsync(host, cancellationToken);
            stored = resolution.Credentials;
            storedFailureMessage = resolution.Success ? null : resolution.FailureMessage;
        }

        var username = string.IsNullOrWhiteSpace(request.Username)
            ? stored?.Username ?? host.Username.Trim()
            : request.Username.Trim();
        if (string.IsNullOrWhiteSpace(username))
        {
            throw new InvalidOperationException("A username is required for SSH connections.");
        }

        var credentials = new ManagedHostSshCredentials(
            username,
            string.IsNullOrWhiteSpace(request.Password) ? stored?.Password : request.Password,
            string.IsNullOrWhiteSpace(request.PrivateKey) ? stored?.PrivateKey : request.PrivateKey,
            string.IsNullOrWhiteSpace(request.PrivateKeyPassphrase) ? stored?.PrivateKeyPassphrase : request.PrivateKeyPassphrase,
            request.PreferStoredCredentials ? null : ResolveExplicitAuthenticationType(request));

        if (string.IsNullOrWhiteSpace(credentials.Password) &&
            string.IsNullOrWhiteSpace(credentials.PrivateKey) &&
            !string.IsNullOrWhiteSpace(storedFailureMessage))
        {
            throw new InvalidOperationException(storedFailureMessage);
        }

        return credentials;
    }

    private static AuthenticationType? ResolveExplicitAuthenticationType(ManagedHostSshCredentialRequest request)
    {
        var hasPassword = !string.IsNullOrWhiteSpace(request.Password);
        var hasPrivateKey = !string.IsNullOrWhiteSpace(request.PrivateKey);

        return (hasPassword, hasPrivateKey) switch
        {
            (true, true) => AuthenticationType.Conditional,
            (true, false) => AuthenticationType.Password,
            (false, true) => AuthenticationType.PrivateKey,
            _ => null
        };
    }

    public ConnectionInfo CreateConnectionInfo(
        ManagedHost host,
        ManagedHostSshCredentials credentials,
        TimeSpan timeout)
    {
        var authMethods = SshAuthenticationBuilder.BuildAuthenticationMethods(host, credentials);
        if (authMethods.Count == 0)
        {
            throw new InvalidOperationException("No supported SSH authentication material was supplied for this host.");
        }

        var info = new ConnectionInfo(host.Hostname.Trim(), host.Port, credentials.Username.Trim(), authMethods.ToArray())
        {
            Timeout = timeout
        };
        ApplyKeyExchangePolicy(info, host.KeyExchangePolicy);
        return info;
    }

    internal static readonly string[] HybridAlgorithms =
        ["mlkem768x25519-sha256", "sntrup761x25519-sha512", "sntrup761x25519-sha512@openssh.com"];

    internal static void ApplyKeyExchangePolicy(ConnectionInfo info, HybridKeyExchangePolicy policy)
    {
        if (policy == HybridKeyExchangePolicy.SystemDefault) return;
        if (!Enum.IsDefined(policy)) throw new InvalidOperationException("Unknown SSH key exchange policy.");
        var algorithms = info.KeyExchangeAlgorithms.ToArray();
        var hybrid = HybridAlgorithms.Where(info.KeyExchangeAlgorithms.ContainsKey).ToArray();
        if (hybrid.Length == 0)
            throw new InvalidOperationException("This SSH client needs an upgrade to support hybrid key exchange.");
        info.KeyExchangeAlgorithms.Clear();
        foreach (var name in hybrid)
            info.KeyExchangeAlgorithms.Add(name, algorithms.First(item => item.Key == name).Value);
        if (policy == HybridKeyExchangePolicy.PreferHybrid)
            foreach (var item in algorithms.Where(item => !HybridAlgorithms.Contains(item.Key)))
                info.KeyExchangeAlgorithms.Add(item.Key, item.Value);
    }

    public SshClient CreateSshClient(
        ManagedHost host,
        ManagedHostSshCredentials credentials,
        TimeSpan timeout,
        TimeSpan? keepAliveInterval = null)
    {
        if (host.Kind == ManagedHostKind.SftpHost)
            throw new NotSupportedException("This action requires an SSH shell. Saved SFTP hosts support file access only.");
        var client = new SshClient(CreateConnectionInfo(host, credentials, timeout));
        if (keepAliveInterval.HasValue)
        {
            client.KeepAliveInterval = keepAliveInterval.Value;
        }

        return VerifyIdentity(client, host);
    }

    public SftpClient CreateSftpClient(
        ManagedHost host,
        ManagedHostSshCredentials credentials,
        TimeSpan timeout, IReadOnlySet<string>? requiredHostKeys = null) =>
        VerifyIdentity(new SftpClient(CreateConnectionInfo(host, credentials, timeout)), host, requiredHostKeys);
    private T VerifyIdentity<T>(T client, ManagedHost host, IReadOnlySet<string>? requiredHostKeys = null) where T : BaseClient
    {
        try
        {
            using var scope = scopeFactory.CreateScope();
            var directory = scope.ServiceProvider.GetRequiredService<SshForwardStore>().DirectoryPath;
            var trust = new ManagedSshHostTrust(directory, host.Hostname, host.Port);
            trust.PreferRecordedAlgorithms(client.ConnectionInfo);
            client.HostKeyReceived += (_, received) =>
            {
                if (requiredHostKeys != null && !requiredHostKeys.Contains(Convert.ToBase64String(received.HostKey)))
                    throw new Renci.SshNet.Common.SshConnectionException("The destination does not match the expected SSH host key.");
                trust.Verify(received.HostKey);
            };
            return client;
        }
        catch { client.Dispose(); throw; }
    }

}

internal sealed record ManagedHostSshCredentialRequest(
    string? Username,
    string? Password,
    string? PrivateKey,
    string? PrivateKeyPassphrase,
    bool PreferStoredCredentials)
{
    public static ManagedHostSshCredentialRequest Stored { get; } =
        new(null, null, null, null, true);
}
