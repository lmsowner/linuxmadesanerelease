// Copyright (c) 2026 LMS Developer. All rights reserved.
// Applicable licence and release scope: see LICENSE.md for details.
using LinuxMadeSane.Application.Contracts;
using LinuxMadeSane.Application.Contracts.Security;
using LinuxMadeSane.Core.Models;
using LinuxMadeSane.Core.Abstractions;
using LinuxMadeSane.Infrastructure.Persistence;
using LinuxMadeSane.Infrastructure.Persistence.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
namespace LinuxMadeSane.Infrastructure.Services.SshForwards;
// Runtime access is restricted to credential IDs in administrator-approved forward definitions.
// Browser requests still use the regular credential service and its session authorisation.
public interface ISshForwardCredentialSource
{
    Task<string> RevisionAsync(Guid id, CancellationToken token);
    Task<SavedConnectionCredential> ResolveAsync(SshPortForward rule, CancellationToken token);
}
public sealed class SshForwardCredentialSource(IServiceScopeFactory scopes, SshForwardStore store) : ISshForwardCredentialSource
{
    public async Task<string> RevisionAsync(Guid id, CancellationToken token)
    {
        using var scope = scopes.CreateScope();
        var entity = await scope.ServiceProvider.GetRequiredService<LinuxMadeSaneDbContext>().SavedConnectionCredentials
            .AsNoTracking().SingleOrDefaultAsync(x => x.Id == id, token);
        return entity?.UpdatedAtUtc.ToString("O") ?? "missing";
    }
    public async Task<SavedConnectionCredential> ResolveAsync(SshPortForward input, CancellationToken token)
    {
        // A background retry has no browser actor. Re-check the persisted grant at each launch.
        var rule = SshForwardDefinition.Validate(input);
        var approved = (await store.ReadAsync(token)).SingleOrDefault(x => x.Id == rule.Id);
        if (approved is not { Enabled: true } ||
            SshForwardDefinition.RuntimeRevision(SshForwardDefinition.Validate(approved)) != SshForwardDefinition.RuntimeRevision(rule))
            throw new UnauthorizedAccessException("The SSH forward was disabled, changed or removed.");

        using var scope = scopes.CreateScope();
        return await ReadBoundAsync(scope.ServiceProvider.GetRequiredService<LinuxMadeSaneDbContext>(),
            scope.ServiceProvider.GetRequiredService<ISecretStore>(), rule, null, false, token);
    }

    internal static async Task<SavedConnectionCredential> ReadBoundAsync(LinuxMadeSaneDbContext db, ISecretStore secrets,
        SshPortForward rule, Guid? actor, bool metadataOnly, CancellationToken token)
    {
        async Task Audit(string action)
        {
            db.SavedCredentialAudits.Add(new SavedCredentialAuditEntity { Id = Guid.NewGuid(), CredentialId = rule.CredentialId,
                ActorUserId = actor, Action = action, OccurredAtUtc = DateTimeOffset.UtcNow });
            await db.SaveChangesAsync(token);
        }

        // Validate and resolve the same row, including on reconnect after a credential edit.
        var entry = await db.SavedConnectionCredentials.AsNoTracking().SingleOrDefaultAsync(x => x.Id == rule.CredentialId, token)
            ?? throw new InvalidOperationException("The saved credential was removed. Select an available credential for this forward.");
        var summary = SavedConnectionCredentialService.Summary(entry);
        try { SshPortForwardService.ValidateCredential(rule, summary); }
        catch (InvalidOperationException)
        {
            await Audit("Access denied");
            throw;
        }

        var mode = entry.Kind.SshAuthentication(summary.HasPrivateKey);
        var password = ManagedHostAuthenticationPolicy.UsesPassword(mode);
        var key = ManagedHostAuthenticationPolicy.UsesPrivateKeyMaterial(mode);
        if ((password && !summary.HasPassword) || (key && !summary.HasPrivateKey))
            throw new InvalidOperationException("The saved SSH credential lacks required login material.");

        if (metadataOnly)
        {
            await Audit("SSH forward binding checked");
            return new(summary, "", "", "");
        }

        async Task<string> Read(string reference) =>
            await secrets.ResolveSecretAsync(reference, token) is { Length: > 0 } value
                ? value : throw new InvalidOperationException("The saved SSH credential is unavailable.");

        var credential = new SavedConnectionCredential(summary, password ? await Read(entry.PasswordReference!) : "",
            key ? await Read(entry.PrivateKeyReference!) : "",
            key && entry.PassphraseReference is { } passphrase ? await Read(passphrase) : "");
        await Audit(actor.HasValue ? "SSH forward login test" : "SSH forward credentials used");
        return credential;
    }
}
