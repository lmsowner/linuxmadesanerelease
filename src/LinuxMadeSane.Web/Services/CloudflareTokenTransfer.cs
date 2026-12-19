// Copyright (c) 2026 LMS Developer. All rights reserved.
// Applicable licence and release scope: see LICENSE.md for details.

// Copyright (c) 2026 LMS Developer. All rights reserved.
using LinuxMadeSane.Application.Services.EdgeGateway;
using LinuxMadeSane.Core.Abstractions;
using LinuxMadeSane.Core.Enums;
using LinuxMadeSane.Core.Models;
using LinuxMadeSane.Core.Models.Ai;
using LinuxMadeSane.Core.Models.Cloudflare;
using LinuxMadeSane.Infrastructure.Persistence;
using LinuxMadeSane.Infrastructure.Services;

namespace LinuxMadeSane.Web.Services;

public sealed record CloudflareTokenDestination(Guid Id, string Name, string Hostname, int Port, string Username);

internal enum CloudflareTokenAcceptance { Saved, Unchanged, Malformed, NoZones, Incompatible }

public sealed record CloudflareShareResult(bool Confirmed, string Message);

public sealed class CloudflareTokenTransfer(ISavedCredentialAccessContext access, IManagedHostStore hosts,
    ICloudflareTokenSender sender, IHostAdministratorCredentials administrators, IServiceScopeFactory scopes)
{
    private static readonly Guid Local = AiLocalMachine.ManagedHostId;
    private async Task AuthorizeAsync(CancellationToken token)
    {
        if (await access.GetAuthenticatedUserIdAsync(token) is null)
            throw new UnauthorizedAccessException("Administrator access is required.");
    }

    private static bool Eligible(ManagedHost host) => host.Kind == ManagedHostKind.LmsHost &&
        !ManagedHostCapabilities.Describe(host).IsLocalLmsHost && !AiLocalMachine.IsLoopbackHostname(host.Hostname);
    private static CloudflareTokenDestination Describe(ManagedHost h) => new(h.Id, h.Name, h.Hostname, h.Port, h.Username);

    public async Task<CloudflareTokenDestination[]> ListAsync(CancellationToken token)
    {
        await AuthorizeAsync(token);
        return (await hosts.ListAsync(token)).Where(Eligible).OrderBy(h => h.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(h => h.Hostname).Select(Describe).ToArray();
    }

    public async Task<CloudflareShareResult> ShareAsync(CloudflareTokenDestination selected, CancellationToken token)
    {
        await AuthorizeAsync(token);
        var host = await hosts.GetAsync(selected.Id, token);
        if (host is null || !Eligible(host) || Describe(host) != selected)
            return new(false, "The server registration changed. Reopen Share token to select a destination.");
        using var scope = scopes.CreateScope();
        var store = scope.ServiceProvider.GetRequiredService<ICloudflareExposureStore>();
        var settings = await store.GetSettingsAsync(Local, token);
        var reference = settings?.ApiTokenSecretReference;
        if (string.IsNullOrEmpty(reference)) return new(false, "Save a Cloudflare API token on this server first.");
        var value = await scope.ServiceProvider.GetRequiredService<ISecretStore>().ResolveSecretAsync(reference, token);
        if (string.IsNullOrEmpty(value)) return new(false, "The saved Cloudflare token is unavailable on this server.");
        var result = await sender.SendAsync(host, new CommandExecutionInput(value, true),
            (username, ct) => administrators.ResolveAsync(host.Id, username, ct), token);
        return DescribeDelivery(result, host.Name);
    }

    internal static CloudflareShareResult DescribeDelivery(CloudflareTokenDelivery result, string host)
    {
        var message = result.Outcome switch
        {
            "saved" => $"Saved the Cloudflare token on {host}.",
            "unchanged" => $"{host} already has this token.",
            "unavailable" => $"Update LMS on {host} and check its service is running to receive a saved token.",
            "administrator" => $"Check the saved SSH administrator credentials for {host}.",
            "incompatible" => $"The token cannot access the Cloudflare zone or account configured on {host}.",
            "empty" => $"Cloudflare returned no visible zones to {host}. Check the token’s Zone Read permission and zone resources.",
            "malformed" => $"{host} received an incomplete or malformed token. Check the saved source token and retry.",
            "provider" when result.CloudflareStatus == 401 => $"Cloudflare rejected the token when {host} requested its zones (HTTP 401). Check that the token is still active.",
            "provider" when result.CloudflareStatus == 403 => $"Cloudflare denied the zone request from {host} (HTTP 403). Check Zone Read access and any source-IP restrictions on the token.",
            "provider" when result.CloudflareStatus == 429 => $"Cloudflare rate-limited the zone request from {host} (HTTP 429). Retry shortly.",
            "provider" => $"Cloudflare could not return the zone list to {host} (HTTP {result.CloudflareStatus}).",
            "offline" => $"{host} could not reach the Cloudflare zones API. Check DNS and outbound HTTPS on {host}.",
            "provider-timeout" => $"Cloudflare did not answer the zone request from {host} in time. Retry shortly.",
            "legacy" => $"{host} rejected the token during its older setup checks. Update LMS on {host} and retry to use the zone check and see the specific result.",
            "storage" => $"{host} could not complete the local token import. Check its LMS service and credential store.",
            "connection" => $"SSH could not complete the transfer to {host}. Check its connection, host key and saved login.",
            _ => $"LMS did not receive a final result from {host}. Check its LMS service and retry."
        };
        return new(result.Outcome is "saved" or "unchanged", message);
    }

    internal static async Task<CloudflareTokenAcceptance> SaveReceivedAsync(IServiceScopeFactory scopes, string input, CancellationToken token)
    {
        string value;
        try { value = CloudflareTokenSetup.NormalizeToken(input); }
        catch (InvalidOperationException) { return CloudflareTokenAcceptance.Malformed; }

        await using var scope = scopes.CreateAsyncScope();
        var provider = scope.ServiceProvider;
        var store = provider.GetRequiredService<ICloudflareExposureStore>();
        var secrets = provider.GetRequiredService<ISecretStore>();
        var original = await store.GetSettingsAsync(Local, token);
        if (original?.ApiTokenSecretReference is { Length: > 0 } current && await secrets.ResolveSecretAsync(current, token) == value)
            return CloudflareTokenAcceptance.Unchanged;

        // A shared token needs a visible zone. Its owning account comes from the same
        // zone response. The full permissions check remains part of Edge Gateway setup.
        using var discovery = CancellationTokenSource.CreateLinkedTokenSource(token);
        discovery.CancelAfter(TimeSpan.FromSeconds(45));
        var zones = await provider.GetRequiredService<ICloudflareZoneService>().ListZonesAsync(value, discovery.Token);
        if (zones.Count == 0) return CloudflareTokenAcceptance.NoZones;

        var db = provider.GetRequiredService<LinuxMadeSaneDbContext>();
        await using var transaction = await db.Database.BeginTransactionAsync(token);
        var now = DateTimeOffset.UtcNow;
        var settings = await store.GetSettingsAsync(Local, token) ?? new CloudflareSettings(Local, "", "", "", "", null, now, now);
        if (!zones.Any(zone => (string.IsNullOrEmpty(settings.ZoneId) || zone.Id == settings.ZoneId) &&
            (string.IsNullOrEmpty(settings.AccountId) || zone.AccountId == settings.AccountId)))
            return CloudflareTokenAcceptance.Incompatible;
        if (settings.ApiTokenSecretReference is { Length: > 0 } latest && latest != original?.ApiTokenSecretReference &&
            await secrets.ResolveSecretAsync(latest, token) == value)
            return CloudflareTokenAcceptance.Unchanged;
        var reference = await secrets.StoreSecretAsync(value, $"cloudflare:{Local:N}", token);
        await store.SaveSettingsAsync(settings with { ApiTokenSecretReference = reference, UpdatedAtUtc = now }, token);
        if (!string.IsNullOrEmpty(settings.ApiTokenSecretReference))
            await secrets.DeleteSecretAsync(settings.ApiTokenSecretReference, token);
        await transaction.CommitAsync(token);
        return CloudflareTokenAcceptance.Saved;
    }
}
