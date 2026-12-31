// Copyright (c) 2026 LMS Developer. All rights reserved.
// Applicable licence and release scope: see LICENSE.md for details.

using LinuxMadeSane.Application.Contracts;
using LinuxMadeSane.Core.Abstractions;
using LinuxMadeSane.Core.Models;
using LinuxMadeSane.Infrastructure.Persistence;
using LinuxMadeSane.Infrastructure.Persistence.Entities;
using LinuxMadeSane.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;

namespace LinuxMadeSane.Tests.Infrastructure;

public sealed class MailCredentialBoundaryTests : IAsyncLifetime
{
    private readonly LinuxMadeSaneDbContext db = new(new DbContextOptionsBuilder<LinuxMadeSaneDbContext>()
        .UseSqlite("Data Source=:memory:").Options);
    private readonly Actor actor = new();
    private readonly Secrets secrets = new();
    private MailRelayCredentialService Mail => new(actor, new SavedConnectionCredentialService(db, secrets, actor), null!);

    public async Task InitializeAsync()
    {
        await db.Database.OpenConnectionAsync();
        await db.Database.EnsureCreatedAsync();
    }

    public Task DisposeAsync() => db.DisposeAsync().AsTask();

    private async Task<Guid> Seed(ConnectionCredentialKind kind, int port = 587)
    {
        var id = Guid.NewGuid();
        db.SavedConnectionCredentials.Add(new SavedConnectionCredentialEntity
        {
            Id = id, Kind = kind, Port = port, Server = "relay.example.test", Username = "Scanner",
            UserId = Guid.NewGuid(), PasswordReference = "password", PrivateKeyReference = "unrelated-key",
            PassphraseReference = "unrelated-passphrase"
        });
        await db.SaveChangesAsync();
        return id;
    }

    [Theory]
    [InlineData(ConnectionCredentialKind.Ssh, 587)]
    [InlineData(ConnectionCredentialKind.LmsSmtp, 587)]
    [InlineData(ConnectionCredentialKind.Smtp, 25)]
    public async Task InvalidProviderIsDeniedBeforeSecretsAreRead(ConnectionCredentialKind kind, int port)
    {
        var id = await Seed(kind, port);
        await Assert.ThrowsAsync<InvalidOperationException>(() => Mail.ResolveProviderAsync(id));
        Assert.Empty(secrets.Reads);
        Assert.Equal("Access denied", (await db.SavedCredentialAudits.SingleAsync()).Action);
    }

    [Fact]
    public async Task ProviderOnlyResolvesThePassword()
    {
        var provider = await Mail.ResolveProviderAsync(await Seed(ConnectionCredentialKind.Smtp));
        Assert.Equal("synthetic", provider.Password);
        Assert.Empty(provider.PrivateKey);
        Assert.Empty(provider.Passphrase);
        Assert.Equal(["password"], secrets.Reads);
        Assert.Equal("Used", (await db.SavedCredentialAudits.SingleAsync()).Action);
    }

    [Theory]
    [InlineData("other.example.test", "Scanner", 587)]
    [InlineData("relay.example.test", "scanner", 587)]
    [InlineData("relay.example.test", "Scanner", 25)]
    public async Task RevealRequiresMatchingEndpointAndAccount(string host, string username, int port)
    {
        await Seed(ConnectionCredentialKind.LmsSmtp, port);
        await Assert.ThrowsAsync<InvalidOperationException>(() => Mail.ReadClientPasswordAsync(host, username));
        Assert.Empty(secrets.Reads);
    }

    [Fact]
    public async Task RevealHasADistinctAuditEntryWithoutSecretMaterial()
    {
        var id = await Seed(ConnectionCredentialKind.LmsSmtp);
        Assert.Equal("synthetic", await Mail.ReadClientPasswordAsync("RELAY.example.test", "Scanner"));
        Assert.Equal(["password"], secrets.Reads);
        var audit = await db.SavedCredentialAudits.SingleAsync();
        Assert.Equal(id, audit.CredentialId);
        Assert.Equal(actor.Id, audit.ActorUserId);
        Assert.Equal("SMTP password revealed", audit.Action);
    }

    [Fact]
    public async Task UnnamedSessionCannotRevealDevicePassword()
    {
        await Seed(ConnectionCredentialKind.LmsSmtp);
        actor.Id = Guid.Empty;
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => Mail.ReadClientPasswordAsync("relay.example.test", "Scanner"));
        Assert.Empty(secrets.Reads);
    }

    [Fact]
    public async Task UnnamedSessionCannotResolveProviderPassword()
    {
        var id = await Seed(ConnectionCredentialKind.Smtp);
        actor.Id = Guid.Empty;
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => Mail.ResolveProviderAsync(id));
        Assert.Empty(secrets.Reads);
        Assert.Equal("Access denied", (await db.SavedCredentialAudits.SingleAsync()).Action);
    }

    [Fact]
    public async Task VaultRechecksTheActorBeforeRevealingAPassword()
    {
        await Seed(ConnectionCredentialKind.LmsSmtp);
        var vault = new SavedConnectionCredentialService(db, secrets, actor);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            vault.RevealSmtpClientPasswordAsync(Guid.NewGuid(), "relay.example.test", "Scanner"));
        Assert.Empty(secrets.Reads);
        Assert.Equal(actor.Id, (await db.SavedCredentialAudits.SingleAsync()).ActorUserId);
    }

    private sealed class Actor : ISavedCredentialAccessContext
    {
        public Guid Id { get; set; } = Guid.NewGuid();
        public Task<Guid?> GetAuthenticatedUserIdAsync(CancellationToken token = default) => Task.FromResult<Guid?>(Id);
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
