// Copyright (c) 2026 LMS Developer. All rights reserved.
// Applicable licence and release scope: see LICENSE.md for details.

using Notice = LinuxMadeSane.Infrastructure.Services.Notifications.Activity;
using NotificationEvents = LinuxMadeSane.Infrastructure.Services.Notifications.NotificationEvents;
using Microsoft.Extensions.Caching.Memory;
using System.Text;
using System.Text.Json;
using LinuxMadeSane.Application.Contracts.HomeLab;
using LinuxMadeSane.Application.Interfaces;
using LinuxMadeSane.Core.Abstractions;
using LinuxMadeSane.Core.Models.RdpOptimizer;

namespace LinuxMadeSane.Infrastructure.Services;

public sealed class DnsCryptService(ILinuxCommandRunner runner, ISavedCredentialAccessContext access, IMemoryCache cache,
    NotificationEvents? notices = null) : IDnsCryptService
{
    // The access context belongs to the current circuit. The systemd service belongs to the host.
    private static readonly SemaphoreSlim Operations = new(1, 1);
    private static readonly SemaphoreSlim CatalogReads = new(1, 1);
    private static readonly object CatalogKey = new();
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private async Task RequireAccessAsync()
    {
        if (await access.GetAuthenticatedUserIdAsync() is null)
            throw new UnauthorizedAccessException("Administrator access is required for DNSCrypt.");
    }

    private async Task<T> AuthorizedAsync<T>(Func<Task<T>> operation)
    {
        await RequireAccessAsync();
        if (!await Operations.WaitAsync(TimeSpan.FromSeconds(5)))
            throw new InvalidOperationException("Another DNSCrypt operation is running. Refresh in a moment.");
        try { return await operation(); }
        finally { Operations.Release(); }
    }

    public Task<DnsCryptStatus> StatusAsync() => AuthorizedAsync(ReadAsync);

    private async Task<DnsCryptStatus> ReadAsync()
    {
        var output = await RunAsync("Check LMS DNSCrypt", DnsCryptCommands.Status);
        var lines = output.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        if (lines.Length < 3) throw new InvalidOperationException("Could not read the DNSCrypt service state.");
        return new(lines[0] == "installed", lines[1] is "running" or "unprotected", lines[2] == "enabled",
            lines.Length > 3 ? DnsCryptConfiguration.Parse(lines[3]) : null, lines[1] == "unprotected");
    }

    // Only the public, verified directory is shared. Filters and selections belong to the editor.
    // A slow catalogue read must not hold up status, test or stop operations.
    public async Task<IReadOnlyList<DnsCryptProvider>> ReadProvidersAsync()
    {
        await RequireAccessAsync();
        await CatalogReads.WaitAsync();
        try
        {
            return cache.Get<IReadOnlyList<DnsCryptProvider>>(CatalogKey)
                ?? await ProvidersAsync(DnsCryptCommands.ReadCatalog);
        }
        finally { CatalogReads.Release(); }
    }

    public Task<IReadOnlyList<DnsCryptProvider>> LoadProvidersAsync() =>
        AuthorizedAsync(() => ProvidersAsync(DnsCryptCommands.Catalog));

    private async Task<IReadOnlyList<DnsCryptProvider>> ProvidersAsync(string command)
    {
        var json = await RunAsync("Load signed DNSCrypt directories", command,
            DnsCryptConfiguration.Render(new(), catalog: true), timeout: 120);
        var providers = JsonSerializer.Deserialize<DnsCryptProvider[]>(json, Json)?
            .Where(p => p.Proto is "DNSCrypt" or "DNSCrypt relay").ToArray() ?? [];
        if (!providers.Any(p => p.IsRelay) || !providers.Any(p => !p.IsRelay))
            throw new InvalidOperationException("DNSCrypt could not verify both public lists. Check outbound HTTPS and try again.");
        return cache.Set(CatalogKey, Array.AsReadOnly(providers), TimeSpan.FromMinutes(15));
    }

    public Task ApplyAsync(DnsCryptSettings settings) => AuthorizedAsync(async () =>
    {
        var validated = settings.Validate();
        var policy = DnsCryptConfiguration.ClientPolicy(validated, HomeLabProxySettings.Interfaces());
        if (validated.Resolvers!.Length + validated.Relays!.Length > 0)
            validated.CheckProviders(await ProvidersAsync(DnsCryptCommands.Catalog));
        return await RunAsync("Configure LMS DNSCrypt", DnsCryptCommands.Apply,
            DnsCryptConfiguration.Render(validated), validated, 180, policy);
    });

    public Task StopAsync() => AuthorizedAsync(() => RunAsync("Stop LMS DNSCrypt", DnsCryptCommands.Stop));
    public Task RemoveAsync() => AuthorizedAsync(() => RunAsync("Remove LMS DNSCrypt", DnsCryptCommands.Remove));
    public Task TestAsync() => AuthorizedAsync(async () =>
    {
        var state = await ReadAsync();
        if (!state.Running || state.Settings is null)
            throw new InvalidOperationException("Start DNSCrypt before testing.");
        return await RunAsync("Test LMS DNSCrypt", DnsCryptCommands.Test, settings: state.Settings, timeout: 30);
    });

    private async Task<string> RunAsync(string description, string script, string? input = null,
        DnsCryptSettings? settings = null, int timeout = 20, string? policy = null)
    {
        var arguments = new List<string> { "-c", DnsCryptCommands.Preamble + "\n" + script, "lms-dnscrypt" };
        if (settings != null)
        {
            arguments.Add(settings.Port.ToString(System.Globalization.CultureInfo.InvariantCulture));
            arguments.AddRange(settings.Addresses.Select(settings.EndpointFor));
        }
        if (policy != null)
            input = Convert.ToBase64String(Encoding.UTF8.GetBytes(policy)) + "\n" + input;
        var request = new LinuxCommandRequest("sh", arguments,
            true, TimeSpan.FromSeconds(timeout), description)
        {
            StandardInputBytes = input == null ? null : Encoding.UTF8.GetBytes(input)
        };
        var result = await runner.RunAsync(request, false);
        if (script == DnsCryptCommands.Apply || script == DnsCryptCommands.Stop ||
            script == DnsCryptCommands.Remove || script == DnsCryptCommands.Test)
        {
            if (result.ExitCode != 0) notices?.Count(Notice.DnsFailure);
            else if (script != DnsCryptCommands.Test)
                notices?.Count(script == DnsCryptCommands.Apply ? Notice.DnsStarted : Notice.DnsStopped);
        }
        if (result.ExitCode != 0)
        {
            var message = result.StandardError.Split('\n').LastOrDefault(line => line.StartsWith("LMS: ", StringComparison.Ordinal));
            throw new InvalidOperationException(message?[5..] ?? $"{description} failed. Check systemd and LMS administrator access on this host.");
        }
        return result.StandardOutput;
    }
}
