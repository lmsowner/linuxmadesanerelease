// Copyright (c) 2026 LMS Developer. All rights reserved.
// Applicable licence and release scope: see LICENSE.md for details.

// Copyright (c) 2026 LMS Developer. All rights reserved.
using System.Text.Json;
using LinuxMadeSane.Core.Abstractions;
using LinuxMadeSane.Core.Models.RdpOptimizer;

namespace LinuxMadeSane.Web.Services;

public sealed class LanIsolation(ILinuxCommandRunner runner, IServiceScopeFactory scopes, PeerChannel channel)
{
    private PeerPin[] approved = [];

    private async Task<string> RunAsync(string action, Guid id, PeerPin[] pins, CancellationToken token)
    {
        var script = await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "Resources/Security/isolation.py"), token);
        var input = JsonSerializer.SerializeToUtf8Bytes(new { action, id = id.ToString("N"), peers = pins.Select(p => PeerChannel.Address(p.Address)).Distinct() });
        var result = await runner.RunAsync(new LinuxCommandRequest("python3", ["-I", "-c", script], true,
            TimeSpan.FromSeconds(20), "Check or change the LMS LAN isolation table") {
                StandardInputBytes = input, SensitiveArgumentIndexes = new HashSet<int> { 2 } }, false, token);
        if (result.ExitCode != 0) throw new InvalidOperationException("Could not verify the isolation table. Check nftables, service permissions and cgroup v2.");
        return result.StandardOutput.Trim();
    }

    public Task<string> StatusAsync(CancellationToken token) => RunAsync("status", Guid.Empty, [], token);

    private async Task VerifyAsync(PeerPin[] pins, CancellationToken token)
    {
        await using var scope = scopes.CreateAsyncScope();
        var links = scope.ServiceProvider.GetRequiredService<LmsManagementLinks>();
        foreach (var pin in pins)
        {
            if (pin.Incoming || !channel.Policy.Pins.Contains(pin) ||
                await links.ProbeAsync(pin.Id, token, pin) == null || !channel.Policy.Pins.Contains(pin))
                throw new InvalidOperationException("Verify the selected certificate registrations again.");
        }
    }

    public async Task<DateTimeOffset> StartAsync(Guid id, Guid[] selected, CancellationToken token)
    {
        var pins = selected.Distinct().Select(host => channel.Policy.Pins.SingleOrDefault(p => !p.Incoming && p.Id == host)
            ?? throw new InvalidOperationException("Enrol every selected peer in Post-quantum protection first.")).ToArray();
        await VerifyAsync(pins, token);
        var deadline = DateTimeOffset.UtcNow.AddMinutes(2);
        if (await RunAsync("start", id, pins, token) != $"test_{id:N}") throw new InvalidOperationException("Isolation test was not verified.");
        approved = pins;
        return deadline;
    }

    public async Task KeepAsync(Guid id, DateTimeOffset deadline, CancellationToken token)
    {
        await VerifyAsync(approved, token);
        if (DateTimeOffset.UtcNow.AddSeconds(5) >= deadline) throw new InvalidOperationException("Too little time left to commit. Test again.");
        if (await RunAsync("keep", id, approved, token) != $"kept_{id:N}") throw new InvalidOperationException("Isolation was not confirmed.");
    }

    public async Task RemoveAsync(Guid id, CancellationToken token)
    {
        if (await RunAsync("remove", id, [], token) != "off") throw new InvalidOperationException("Verify LAN isolation status.");
    }
}
