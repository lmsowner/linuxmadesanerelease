// Copyright (c) 2026 LMS Developer. All rights reserved.
// Applicable licence and release scope: see LICENSE.md for details.

using LinuxMadeSane.Application.Contracts;
using LinuxMadeSane.Application.Contracts.Security;
using LinuxMadeSane.Core.Abstractions;
using LinuxMadeSane.Core.Models;
using LinuxMadeSane.Infrastructure.Persistence;
using LinuxMadeSane.Infrastructure.Persistence.Entities;
using LinuxMadeSane.Infrastructure.Services;
using LinuxMadeSane.Infrastructure.Services.SshForwards;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace LinuxMadeSane.Tests.Infrastructure;

public sealed class SshForwardCredentialTests : IAsyncLifetime
{
    private readonly LinuxMadeSaneDbContext db = new(new DbContextOptionsBuilder<LinuxMadeSaneDbContext>()
        .UseSqlite("Data Source=:memory:").Options);
    private readonly Actor actor = new();
    private readonly Secrets secrets = new();
    private readonly Processes processes = new();
    private readonly DirectoryInfo temp = Directory.CreateTempSubdirectory("forward-test-");
    private readonly SshForwardSupervisor supervisor;
    private readonly SshPortForwardService service;
    private readonly SshPortForward rule = new() { Name = "Office", CredentialId = Guid.NewGuid(), Server = "SSH.example.test", Username = "Admin" };
    private readonly SavedConnectionCredentialEntity entry;

    public SshForwardCredentialTests()
    {
        var store = new SshForwardStore(new(temp.FullName));
        supervisor = new(store, processes, null!, NullLogger<SshForwardSupervisor>.Instance);
        service = new(store, supervisor, new SavedConnectionCredentialService(db, secrets, actor), actor, null!, processes);
        entry = new SavedConnectionCredentialEntity
        {
            Id = rule.CredentialId, Kind = ConnectionCredentialKind.Ssh, Port = 22, Server = "ssh.example.test",
            Username = "Admin", UserId = Guid.NewGuid(), PasswordReference = "password",
            PrivateKeyReference = "key", PassphraseReference = "passphrase"
        };
    }

    public async Task InitializeAsync()
    {
        await db.Database.OpenConnectionAsync();
        await db.Database.EnsureCreatedAsync();
        db.SavedConnectionCredentials.Add(entry);
        await db.SaveChangesAsync();
    }

    public async Task DisposeAsync()
    {
        supervisor.Dispose();
        await db.DisposeAsync();
        temp.Delete(true);
    }

    [Theory]
    [InlineData("other.example.test", 22, "Admin")]
    [InlineData("ssh.example.test", 2222, "Admin")]
    [InlineData("ssh.example.test", 22, "admin")]
    public async Task WrongDestinationCannotReadSecretsOrSave(string host, int port, string username)
    {
        var draft = rule with { Server = host, SshPort = port, Username = username };
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.TestConnectionAsync(draft));
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.SaveAsync(draft));
        Assert.Empty(secrets.Reads);
        Assert.Equal(0, processes.Starts);
        Assert.Empty(await service.ListAsync());
        Assert.Equal(2, await db.SavedCredentialAudits.CountAsync(a => a.Action == "Access denied" && a.ActorUserId == actor.Id));
    }

    [Fact]
    public async Task InvalidRuleRejectedBeforeSecrets()
    {
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.TestConnectionAsync(rule with { ListenPort = -1 }));
        Assert.Empty(secrets.Reads);
    }

    [Fact]
    public async Task DirectForwardDoesNotUnlockSecretsOrAllowChangedTargets()
    {
        actor.Direct = true;
        var vault = new SavedConnectionCredentialService(db, secrets, actor);
        Assert.Single(await vault.ListAsync(Guid.Empty));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => vault.ResolveAsync(Guid.Empty, entry.Id));
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.TestConnectionAsync(rule with { Server = "different.test" }));
        await service.SaveAsync(rule);
        Assert.Empty(secrets.Reads);
        Assert.Single(await service.ListAsync());
    }

    [Fact]
    public async Task TrustedLoginEditCannotRetargetStoredSecrets()
    {
        actor.Direct = true;
        var vault = new SavedConnectionCredentialService(db, secrets, actor);
        // Use a password-only row. The forward fixture also holds unrelated key material.
        entry.PrivateKeyReference = entry.PassphraseReference = null;
        await db.SaveChangesAsync();
        var edit = new SavedConnectionCredentialEditor { Id = entry.Id, Kind = entry.Kind, Name = "Office SSH",
            Server = entry.Server, Username = entry.Username, Port = entry.Port };
        await vault.SaveAsync(Guid.Empty, edit);
        secrets.Reads.Clear();
        edit.Server = "second.example.test";
        await Assert.ThrowsAsync<InvalidOperationException>(() => vault.SaveAsync(Guid.Empty, edit));
        Assert.Empty(secrets.Reads);
        actor.Direct = false;
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => vault.SaveAsync(Guid.Empty, edit));
    }

    [Fact]
    public async Task ReusableKeyAcceptsDifferentHostsAndUsersButRetainsExplicitRestrictions()
    {
        actor.Direct = true;
        entry.Kind = ConnectionCredentialKind.SshKeyPair;
        entry.Server = entry.Username = "";
        await db.SaveChangesAsync();
        var vault = new SavedConnectionCredentialService(db, secrets, actor);
        foreach (var destination in new[] { ("first.example.test", 22, "alice"), ("second.example.test", 2222, "bob") })
        {
            var login = await vault.ResolveHostLoginAsync(entry.Id, destination.Item1, destination.Item2, destination.Item3);
            Assert.Equal(entry.Id, login.Summary.Id);
        }
        entry.Username = "alice";
        await db.SaveChangesAsync();
        await Assert.ThrowsAsync<InvalidOperationException>(() => vault.ResolveHostLoginAsync(entry.Id, "second.example.test", 2222, "bob"));
        actor.Direct = false;
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => vault.ResolveHostLoginAsync(entry.Id, "first.example.test", 22, "alice"));
    }

    [Fact]
    public async Task TrustedHostLoginRechecksTheDestinationAndTheCurrentSession()
    {
        var vault = new SavedConnectionCredentialService(db, secrets, actor);
        actor.Direct = true;
        await Assert.ThrowsAsync<InvalidOperationException>(() => vault.ResolveHostLoginAsync(entry.Id, "other.test", 22, "Admin"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => vault.ResolveHostLoginAsync(entry.Id, rule.Server, 2222, "Admin"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => vault.ResolveHostLoginAsync(entry.Id, rule.Server, 22, "root"));
        Assert.Empty(secrets.Reads);
        var login = await vault.ResolveHostLoginAsync(entry.Id, rule.Server, 22, "Admin");
        Assert.Equal(entry.Id, login.Summary.Id);
        Assert.NotEmpty(secrets.Reads);
        secrets.Reads.Clear();
        actor.Direct = false;
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => vault.ResolveHostLoginAsync(entry.Id, rule.Server, 22, "Admin"));
        Assert.Empty(secrets.Reads);
    }

    [Fact]
    public async Task UnnamedActorCannotUseCredentials()
    {
        actor.Id = Guid.Empty;
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => service.SaveAsync(rule));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => service.TestConnectionAsync(rule));
        Assert.Empty(secrets.Reads);
        Assert.Equal(0, processes.Starts);
    }

    [Fact]
    public async Task SaveOnlyChecksMetadataAndKeepsStopAvailable()
    {
        await service.SaveAsync(rule);
        Assert.Empty(secrets.Reads);
        Assert.Single(await service.ListAsync());
        db.SavedConnectionCredentials.Remove(entry);
        await db.SaveChangesAsync();
        await service.SetEnabledAsync(rule.Id, false);
        Assert.False((await service.ListAsync()).Single().Forward.Enabled);
    }

    [Theory]
    [InlineData(ConnectionCredentialKind.Ssh, "password")]
    [InlineData(ConnectionCredentialKind.SshKeyPair, "key,passphrase")]
    [InlineData(ConnectionCredentialKind.Sftp, "key,passphrase")]
    [InlineData(ConnectionCredentialKind.SshKeyAndPassword, "password,key,passphrase")]
    public async Task LoginReadsOnlyRequiredMaterial(ConnectionCredentialKind kind, string expected)
    {
        entry.Kind = kind;
        if (kind == ConnectionCredentialKind.SshKeyPair) entry.Username = entry.Server = "";
        await db.SaveChangesAsync();
        await Assert.ThrowsAsync<SimulatedLogin>(() => service.TestConnectionAsync(rule));
        Assert.Equal(expected.Split(','), secrets.Reads);
        Assert.Equal(1, processes.Starts);
    }

    [Fact]
    public async Task BackgroundReadsRequireACurrentEnabledRuleAndRecheckTheSavedEndpoint()
    {
        using var provider = new ServiceCollection().AddSingleton(db).AddSingleton<ISecretStore>(secrets).BuildServiceProvider();
        var store = new SshForwardStore(new(temp.FullName));
        var runtime = new SshForwardCredentialSource(provider.GetRequiredService<IServiceScopeFactory>(), store);

        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => runtime.ResolveAsync(rule, default));
        await store.WriteAsync([rule with { Enabled = false }], default);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => runtime.ResolveAsync(rule, default));
        await store.WriteAsync([rule], default);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => runtime.ResolveAsync(rule with { TargetPort = 8081 }, default));
        entry.Server = "changed.example.test";
        await db.SaveChangesAsync();
        await Assert.ThrowsAsync<InvalidOperationException>(() => runtime.ResolveAsync(rule, default));
        Assert.Empty(secrets.Reads);

        entry.Server = rule.Server;
        entry.PasswordReference = "rotated";
        await db.SaveChangesAsync();
        var login = await runtime.ResolveAsync(rule, default);
        Assert.Equal(["rotated"], secrets.Reads);
        Assert.Empty(login.PrivateKey);
        Assert.Empty(login.Passphrase);
        Assert.True(await db.SavedCredentialAudits.AnyAsync(a => a.Action == "SSH forward credentials used" && a.ActorUserId == null));
    }

    [Fact]
    public async Task CredentialsCannotCrossActorsOrProtocols()
    {
        var vault = new SavedConnectionCredentialService(db, secrets, actor);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => vault.ResolveAsync(Guid.NewGuid(), rule, metadataOnly: false));
        entry.Kind = ConnectionCredentialKind.Smtp;
        await db.SaveChangesAsync();
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.TestConnectionAsync(rule));
        Assert.Empty(secrets.Reads);
    }

    private sealed class Actor : ISavedCredentialAccessContext
    {
        public Guid Id { get; set; } = Guid.NewGuid();
        public bool Direct { get; set; }
        public Task<bool> HasDirectLanAdminAsync(CancellationToken token = default) => Task.FromResult(Direct);
        public Task<Guid?> GetInventoryActorAsync(CancellationToken token = default) => Task.FromResult<Guid?>(Direct ? Guid.Empty : Id);
        public Task<Guid?> GetAuthenticatedUserIdAsync(CancellationToken token = default) => Task.FromResult<Guid?>(Id);
    }

    private sealed class SimulatedLogin : Exception;
    private sealed class Processes : ISshForwardProcessFactory
    {
        public int Starts { get; private set; }
        public Task<ISshForwardProcess> StartAsync(SshPortForward rule, SavedConnectionCredential credential, CancellationToken token, bool loginOnly = false)
        {
            Starts++;
            Assert.True(loginOnly);
            throw new SimulatedLogin();
        }
    }

    private sealed class Secrets : ISecretStore
    {
        public List<string> Reads { get; } = [];
        public Task<string?> ResolveSecretAsync(string reference, CancellationToken token = default)
        {
            Reads.Add(reference);
            return Task.FromResult<string?>("synthetic");
        }
        public Task<SecretReferenceMetadata?> GetMetadataAsync(string reference, CancellationToken token = default) => throw new NotSupportedException();
        public Task<string> StoreSecretAsync(string value, string purpose, CancellationToken token = default) => throw new NotSupportedException();
        public Task DeleteSecretAsync(string reference, CancellationToken token = default) => throw new NotSupportedException();
    }
}
