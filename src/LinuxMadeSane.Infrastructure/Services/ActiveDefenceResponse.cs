// Copyright (c) 2026 LMS Developer. All rights reserved.
// Applicable licence and release scope: see LICENSE.md for details.

// Copyright (c) 2026 LMS Developer. All rights reserved.
using System.Net;
using LinuxMadeSane.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using System.Text.Json;
using LinuxMadeSane.Core.Abstractions;
namespace LinuxMadeSane.Infrastructure.Services;

public sealed record DefenceAction(string Id, string Type, string[] Sources, int[] Ports, long Until);
public sealed class DefencePolicy
{
    public string Mode { get; set; } = "Monitor";
    public string[] ManagementSources { get; set; } = [];
    public string[] ContainmentSources { get; set; } = [];
    public int RecoveryPort { get; set; } = 22;
    public int SshPort { get; set; } = 22;
    public int[] ProtectedPorts { get; set; } = [];
    public int[] LockdownPorts { get; set; } = [];
    public int BlockSeconds { get; set; } = 600;
    public int AutoLockdownThreshold { get; set; }
    public bool Escalate { get; set; }
    public int MaxBlockSeconds { get; set; } = 86400;
    public bool AllowScopedSsh { get; set; }
    public bool AllowPortalBlocks { get; set; }
}
public sealed record DefenceResponseState(string Mode, DefenceAction[] Actions, string[] ManagementSources)
{
    public DefencePolicy Policy { get; init; } = new();
}
public sealed class ActiveDefenceResponse(LocalUfwFirewallService firewall, ITrustedNetworkStore trusted,LinuxMadeSaneDbContext db,IConfiguration config)
{
    public async Task<DefenceResponseState> StatusAsync(CancellationToken ct) =>
        JsonSerializer.Deserialize<DefenceResponseState>(await firewall.RunDefenceAsync("status", "", [], ct), JsonSerializerOptions.Web)
            ?? throw new InvalidOperationException("Containment state unavailable.");

    public Task ConfigureAsync(DefencePolicy policy, string? operatorAddress, CancellationToken ct) =>
        ExecuteAsync("configure", JsonSerializer.Serialize(policy,JsonSerializerOptions.Web),operatorAddress,ct);

    public async Task ChangeAsync(string action, string value, string? operatorAddress, CancellationToken ct)
    {
        if (action is not ("block" or "portal-block" or "lockdown" or "confirm" or "extend" or "remove")) throw new ArgumentException("Unknown containment action.");
        if (action is "block" or "portal-block" && (!IPAddress.TryParse(value, out var ip) || ip.ToString() != value || value.Contains('%')))
            throw new ArgumentException("Invalid source address.");
        if (action is "confirm" or "extend" or "remove" && !Guid.TryParseExact(value, "N", out _)) throw new ArgumentException("Invalid action identifier.");
        await ExecuteAsync(action,value,operatorAddress,ct);
    }
    public Task RespondToSshAsync(LinuxMadeSane.Connect.Protocol.Models.SshProtectionRequest request, CancellationToken ct)
    {
        if (!request.Valid()) throw new ArgumentException("Invalid SSH scope.");
        return ExecuteAsync("ssh-response", JsonSerializer.Serialize(request), request.OperatorAddress, ct);
    }

    private async Task ExecuteAsync(string action,string value,string? operatorAddress,CancellationToken ct)
    {
        if (action=="remove")
        {
            await firewall.RunDefenceAsync(action,value,[],ct);
            return;
        }
        var ports = await db.EdgeGatewayRoutes.AsNoTracking().Where(r=>r.Enabled).Select(r=>r.TargetPort).Distinct().ToListAsync(ct);
        var urls=(config["URLS"] ?? config["ASPNETCORE_URLS"] ?? config["DOTNET_URLS"] ?? "").Split(';')
            .Concat(config.GetSection("Server:Urls").Get<string[]>() ?? [])
            .Concat(config.GetSection("Kestrel:Endpoints").GetChildren().Select(section=>section["Url"] ?? ""));
        foreach (var url in urls)
            if (Uri.TryCreate(url.Replace("://*:","://localhost:").Replace("://+:","://localhost:"),UriKind.Absolute,out var parsed) && parsed.Port>0) ports.Add(parsed.Port);
        if (int.TryParse(config["Setup:HttpsPort"],out var setupPort)) ports.Add(setupPort);
        var excluded = (await trusted.ListAsync(ct)).Where(n => n.IsEnabled && n.IsTrustedAccessEnabled).Select(n => n.AddressOrCidr).ToList();
        if (IPAddress.TryParse(operatorAddress, out var remote)) excluded.Add(remote.ToString());
        await firewall.RunDefenceAsync(action, value, excluded.ToArray(), ct,ports.Distinct().ToArray());
    }
}
