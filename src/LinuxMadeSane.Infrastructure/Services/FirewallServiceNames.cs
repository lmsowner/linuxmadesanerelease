// Copyright (c) 2026 LMS Developer. All rights reserved.
// Applicable licence and release scope: see LICENSE.md for details.

// Copyright (c) 2026 LMS Developer. All rights reserved.
using System.Text.RegularExpressions;
using LinuxMadeSane.Application.Contracts.Security;
using LinuxMadeSane.Core.Abstractions;
using LinuxMadeSane.Core.Models.RdpOptimizer;

namespace LinuxMadeSane.Infrastructure.Services;

public sealed partial class LocalUfwFirewallService
{
    public sealed record ListenerOwner(string Description, string Process);

    // Keep display metadata out of the endpoint identity used to revalidate firewall trials.
    public static async Task<Dictionary<FirewallListeningPortViewModel,ListenerOwner>> ServiceNamesAsync(
        ILinuxCommandRunner runner, IReadOnlyList<FirewallListeningPortViewModel> listeners, CancellationToken ct)
    {
        var sockets = await runner.RunAsync(new LinuxCommandRequest("ss", ["-H", "-lntup"], true,
            TimeSpan.FromSeconds(4), "Identify local listening services") { IsOptionalExternalTool = true }, false, ct);
        if (sockets.ExitCode != 0) return [];
        var units = new Dictionary<string,string>();
        string Unit(string pid)
        {
            if (units.TryGetValue(pid, out var known)) return known;
            if (units.Count >= 512) return "";
            try
            {
                var path = File.ReadAllText($"/proc/{pid}/cgroup");
                return units[pid] = Regex.Match(path, @"/([A-Za-z0-9_.@:-]+\.service)(?:/|\s|$)").Groups[1].Value;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return units[pid] = ""; }
        }
        var bindings = Owners(sockets.StandardOutput, listeners, Unit).ToArray();
        var names = units.Values.Where(s => s.Length > 0).Distinct().ToArray();
        string output = "";
        if (names.Length > 0)
        {
            var result = await runner.RunAsync(new LinuxCommandRequest("systemctl",
                ["show", "--no-pager", "--property=Id,Description", "--", .. names], false,
                TimeSpan.FromSeconds(3), "Read listening service descriptions") { IsOptionalExternalTool = true }, false, ct);
            output = result.StandardOutput;
        }
        return Describe(bindings, output);
    }

    internal static IEnumerable<(FirewallListeningPortViewModel Endpoint, string Process, string Unit)> Owners(
        string output, IReadOnlyList<FirewallListeningPortViewModel> listeners, Func<string,string> unit)
    {
        var known = listeners.ToHashSet();
        foreach (var line in SplitLines(output))
        {
            var parts = line.Split((char[]?)null, 7, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 7 || !TryParseSocketEndpoint(parts[4], out var address, out var port)) continue;
            var endpoint = new FirewallListeningPortViewModel(parts[0], port, address);
            if (!known.Contains(endpoint)) continue;
            foreach (Match m in Regex.Matches(parts[6], "\"([^\"\\r\\n]{1,64})\",pid=([0-9]{1,10}),"))
                yield return (endpoint, m.Groups[1].Value, unit(m.Groups[2].Value));
        }
    }

    internal static Dictionary<FirewallListeningPortViewModel,ListenerOwner> Describe(
        IEnumerable<(FirewallListeningPortViewModel Endpoint, string Process, string Unit)> bindings, string output)
    {
        var descriptions = new Dictionary<string,string>();
        foreach (var block in output.ReplaceLineEndings("\n").Split("\n\n"))
        {
            var lines = block.Split('\n');
            var id = lines.FirstOrDefault(s => s.StartsWith("Id="))?[3..];
            var label = lines.FirstOrDefault(s => s.StartsWith("Description="))?[12..].Trim();
            if (id != null && !string.IsNullOrEmpty(label) && label != id) descriptions[id] = label;
        }
        string Label(string name, string unit) => name switch
        {
            "docker-proxy" => "Docker published port",
            "cloudflared" => "Cloudflare Tunnel connector",
            "caddy" => "Caddy web server",
            "sshd" or "sshd-session" => "OpenSSH server",
            "smbd" => "Samba file sharing",
            "nmbd" => "Samba network discovery",
            "tailscaled" => "Tailscale VPN",
            "systemd-resolve" => "System DNS resolver",
            "xrdp" => "Remote Desktop server",
            "avahi-daemon" => "Local network discovery",
            _ when name.StartsWith("LinuxMadeSane.W") => "Linux Made Sane",
            _ => descriptions.GetValueOrDefault(unit, "Description unavailable")
        };
        return bindings.GroupBy(b => b.Endpoint).ToDictionary(g => g.Key, g =>
        {
            // systemd can hold a copy of a socket after handing it to the actual service.
            var services = g.Where(b => b.Process != "systemd").Select(b => Label(b.Process, b.Unit)).Distinct();
            return new ListenerOwner(string.Join(" · ", services.DefaultIfEmpty("System socket activation")),
                string.Join(", ", g.Select(b => b.Process).Distinct()));
        });
    }
}
