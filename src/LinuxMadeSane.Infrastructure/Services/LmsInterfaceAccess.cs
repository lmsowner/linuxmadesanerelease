// Copyright (c) 2026 LMS Developer. All rights reserved.
// Applicable licence and release scope: see LICENSE.md for details.

// Copyright (c) 2026 LMS Developer. All rights reserved.
using System.Net;
using System.Net.NetworkInformation;
using System.Text.Json;
using LinuxMadeSane.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace LinuxMadeSane.Infrastructure.Services;

public sealed record LmsInterfaceRule(Guid Id, string[] Addresses, string[] Allow, string[] Block);
public sealed record InterfaceTest(Guid Id, DateTimeOffset Started, string? VerifyAddress, string? Client)
{
    public DateTimeOffset Deadline => Started.AddMinutes(2);
}
public sealed record InterfaceSettings(Guid Revision, LmsInterfaceRule[] Rules, InterfaceTest? Test);

// Only the LMS HTTP pipeline consumes this policy. Tests live in memory until verified.
// Serialize changes with list edits, including scheduled geographic/feed refreshes.
public sealed class LmsInterfaceAccess(IServiceScopeFactory scopes, TimeProvider clock, ILogger<LmsInterfaceAccess> logger)
{
    private const string Key = "network:lms-interface-access:v1";
    private sealed record Snapshot(InterfaceSettings Settings, Dictionary<string, Func<IPAddress,bool>> Filters, Snapshot? Previous);
    private volatile Snapshot? current;
    private static SemaphoreSlim Gate => NetworkThreatProtection.Changes;
    internal void Invalidate() => current = null;

    internal static async Task<LmsInterfaceRule[]> ReadRulesAsync(LinuxMadeSaneDbContext db, CancellationToken ct)
    {
        var json = await db.InfrastructureStates.AsNoTracking().Where(s => s.Key == Key).Select(s => s.Json).SingleOrDefaultAsync(ct);
        return json is null ? [] : JsonSerializer.Deserialize<LmsInterfaceRule[]>(json) ?? throw new JsonException();
    }

    private static Snapshot Compile(LmsInterfaceRule[] rules, NetworkAddressList[] lists, InterfaceTest? test = null, Snapshot? previous = null)
    {
        var names = rules.SelectMany(r => r.Allow.Concat(r.Block)).ToHashSet();
        var indexes = lists.Where(l => names.Contains(l.Name)).ToDictionary(l => l.Name, NetworkAddressLists.Matcher);
        var filters = new Dictionary<string, Func<IPAddress,bool>>();
        foreach (var rule in rules)
        {
            var valid = rule.Allow.Concat(rule.Block).All(indexes.ContainsKey);
            bool Permit(IPAddress ip) => valid && !rule.Block.Any(name => indexes[name](ip)) &&
                (rule.Allow.Length == 0 || rule.Allow.Any(name => indexes[name](ip)));
            foreach (var address in rule.Addresses) filters.Add(address, Permit);
        }
        return new(new(Guid.NewGuid(), rules, test), filters, previous);
    }

    private async Task<Snapshot> LoadLockedAsync(CancellationToken ct)
    {
        if (current is { } state)
        {
            if (state.Settings.Test is { } test && clock.GetUtcNow() >= test.Deadline)
                return current = state.Previous!;
            return state;
        }
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<LinuxMadeSaneDbContext>();
        var rules = await ReadRulesAsync(db, ct);
        return current = Compile(rules, rules.Length == 0 ? [] :
            await scope.ServiceProvider.GetRequiredService<NetworkAddressLists>().ReadAsync(ct));
    }

    private async ValueTask<Snapshot> GetAsync(CancellationToken ct)
    {
        var state = current;
        if (state != null && (state.Settings.Test is not { } test || clock.GetUtcNow() < test.Deadline)) return state;
        await Gate.WaitAsync(ct);
        try { return await LoadLockedAsync(ct); }
        finally { Gate.Release(); }
    }

    public async Task<InterfaceSettings> ReadAsync(CancellationToken ct) => (await GetAsync(ct)).Settings;
    private static string? Canonical(IPAddress? ip) => (ip?.IsIPv4MappedToIPv6 == true ? ip.MapToIPv4() : ip)?.ToString();

    public async ValueTask<bool> PermitsAsync(IPAddress local, IPAddress? remote, CancellationToken ct)
    {
        if (IPAddress.IsLoopback(local)) return true;
        var state = await GetAsync(ct);
        return !state.Filters.TryGetValue(Canonical(local)!, out var matches) || remote != null && matches(remote);
    }

    internal async Task VerifyListEditLockedAsync(string name, NetworkAddressList[] lists, IPAddress local, IPAddress client, CancellationToken ct)
    {
        var snapshot = await LoadLockedAsync(ct);
        if (snapshot.Settings.Test != null)
            throw new InvalidOperationException("Finish the LMS interface test before editing address lists.");
        var target = Canonical(local)!;
        var rule = snapshot.Settings.Rules.SingleOrDefault(r => r.Addresses.Contains(target));
        if (rule != null && (rule.Allow.Contains(name) || rule.Block.Contains(name)) &&
            !Compile([rule], lists).Filters[target](client))
            throw new InvalidOperationException("That list change would block this LMS connection. Check your interface rules first.");
    }

    internal Func<HashSet<string>> LocalAddresses { get; init; } = () => NetworkInterface.GetAllNetworkInterfaces()
        .SelectMany(n => n.GetIPProperties().UnicastAddresses).Select(a => a.Address)
        .Where(ip => !IPAddress.IsLoopback(ip) && !ip.IsIPv6LinkLocal).Select(ip => ip.ToString()).ToHashSet();

    public async Task StartAsync(Guid revision, LmsInterfaceRule input, bool remove, IPAddress? local, IPAddress? remote, CancellationToken ct)
    {
        await Gate.WaitAsync(ct);
        try
        {
            var saved = await LoadLockedAsync(ct);
            if (saved.Settings.Revision != revision || saved.Settings.Test != null)
                throw new InvalidOperationException("Access settings changed. Refresh before starting a test.");
            var next = saved.Settings.Rules.Where(r => r.Id != input.Id).ToList();
            if ((input.Id != Guid.Empty && next.Count == saved.Settings.Rules.Length) || (remove && input.Id == Guid.Empty))
                throw new InvalidOperationException("Refresh the interface rules before continuing.");
            await using var scope = scopes.CreateAsyncScope();
            var lists = await scope.ServiceProvider.GetRequiredService<NetworkAddressLists>().ReadAsync(ct);
            if (!remove)
            {
                var available = LocalAddresses();
                if (input.Addresses.Length == 0 || input.Addresses.Any(a => !available.Contains(a)))
                    throw new InvalidOperationException("Choose a current interface address on this server.");
                if (next.SelectMany(r => r.Addresses).Intersect(input.Addresses).Any())
                    throw new InvalidOperationException("An address already has a rule. Edit that rule or choose another interface.");
                if (input.Allow.Length + input.Block.Length == 0 || input.Allow.Intersect(input.Block).Any())
                    throw new InvalidOperationException("Choose at least one list. Use each list only once.");
                if (input.Allow.Concat(input.Block).Except(lists.Select(l => l.Name)).Any())
                    throw new InvalidOperationException("A list is unavailable. Refresh and choose an existing list.");
                next.Add(new(input.Id == Guid.Empty ? Guid.NewGuid() : input.Id, input.Addresses.Distinct().ToArray(),
                    input.Allow.Distinct().ToArray(), input.Block.Distinct().ToArray()));
            }
            var target = Canonical(local);
            var verify = !remove && target != null && input.Addresses.Contains(target);
            var test = new InterfaceTest(Guid.NewGuid(), clock.GetUtcNow(), verify ? target : null, Canonical(remote));
            var pending = Compile(next.ToArray(), lists, test, saved);
            if (!remove && (local == null || remote == null || verify && !pending.Filters[target!](remote)))
                throw new InvalidOperationException("Cannot confirm that your current connection will still work. Check your client address and lists.");
            current = pending;
        }
        finally { Gate.Release(); }
    }

    public async Task FinishAsync(Guid id, bool keep, IPAddress? local, IPAddress? remote, DateTimeOffset opened, CancellationToken ct)
    {
        await Gate.WaitAsync(ct);
        try
        {
            var state = await LoadLockedAsync(ct);
            if (state.Settings.Test is not { } test || test.Id != id)
                throw new InvalidOperationException("This test ended. Refresh to see the saved rules.");
            if (!keep) { current = state.Previous; return; }
            if (test.Client != Canonical(remote) || test.VerifyAddress != null &&
                (test.VerifyAddress != Canonical(local) || opened <= test.Started))
                throw new InvalidOperationException("Open Address lists in a new window from the same device and confirm there.");
            await using var scope = scopes.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<LinuxMadeSaneDbContext>();
            var json = JsonSerializer.Serialize(state.Settings.Rules);
            await db.Database.ExecuteSqlInterpolatedAsync($"INSERT INTO infrastructure_state (Key,Json,UpdatedAtUtc) VALUES ({Key},{json},{clock.GetUtcNow()}) ON CONFLICT(Key) DO UPDATE SET Json=excluded.Json, UpdatedAtUtc=excluded.UpdatedAtUtc",ct);
            current = state with { Previous = null, Settings = state.Settings with { Test = null, Revision = Guid.NewGuid() } };
            logger.LogInformation("Saved LMS web access rules for {Count} addresses", state.Filters.Count);
        }
        finally { Gate.Release(); }
    }
}
