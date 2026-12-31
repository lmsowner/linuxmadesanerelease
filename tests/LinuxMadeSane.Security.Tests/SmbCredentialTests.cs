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

public sealed class SmbCredentialTests : IAsyncLifetime
{
    private readonly LinuxMadeSaneDbContext db = new(new DbContextOptionsBuilder<LinuxMadeSaneDbContext>()
        .UseSqlite("Data Source=:memory:").Options);
    private readonly Actor actor = new();
    private readonly Secrets secrets = new();

    public async Task InitializeAsync()
    {
        await db.Database.OpenConnectionAsync();
        await db.Database.EnsureCreatedAsync();
    }

    public Task DisposeAsync() => db.DisposeAsync().AsTask();

    [Fact]
    public async Task DirectAdminCanSaveAndUseOnlyTheMatchingSmbLogin()
    {
        actor.Direct = true;
        var vault = new SavedConnectionCredentialService(db, secrets, actor);
        var editor = new SavedConnectionCredentialEditor
        {
            Name = "NAS", Kind = ConnectionCredentialKind.Smb, Server = "nas.test",
            Username = "test", Password = "synthetic", Domain = "office", Port = 445
        };
        var item = await vault.SaveAsync(Guid.Empty, editor);
        Assert.Single(await vault.ListAsync(Guid.Empty));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => vault.ResolveAsync(Guid.Empty, item.Id));
        Task<string> Use(string host = "NAS.test", string user = "test", string domain = "office") =>
            vault.ResolveSmbPasswordAsync(item.Id, host, user, domain);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => Use("other.test"));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => Use(user: "other"));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => Use(domain: "other"));
        editor.Id = item.Id;
        editor.Password = "";
        editor.Server = "other.test";
        await Assert.ThrowsAsync<InvalidOperationException>(() => vault.SaveAsync(Guid.Empty, editor));
        actor.Direct = false;
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => Use());
        Assert.Empty(secrets.Reads);
        actor.Direct = true;
        Assert.Equal("synthetic", await Use());
        Assert.Single(secrets.Reads);
    }

    private sealed class Actor : ISavedCredentialAccessContext
    {
        public Guid Id { get; set; } = Guid.NewGuid();
        public bool Direct { get; set; }
        public Task<bool> HasDirectLanAdminAsync(CancellationToken token = default) => Task.FromResult(Direct);
        public Task<Guid?> GetInventoryActorAsync(CancellationToken token = default) => Task.FromResult<Guid?>(Direct ? Guid.Empty : Id);
        public Task<Guid?> GetAuthenticatedUserIdAsync(CancellationToken token = default) => Task.FromResult<Guid?>(null);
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
        public Task<string> StoreSecretAsync(string value, string purpose, CancellationToken token = default) => Task.FromResult("reference");
        public Task DeleteSecretAsync(string reference, CancellationToken token = default) => throw new NotSupportedException();
    }
}
