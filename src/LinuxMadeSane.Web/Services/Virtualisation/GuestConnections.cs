// Copyright (c) 2026 LMS Developer. See LICENSE.md.
using System.Net;
using System.Net.NetworkInformation;
using System.Xml.Linq;
using LinuxMadeSane.Application.Contracts;
using LinuxMadeSane.Application.Contracts.EdgeGateway;
using LinuxMadeSane.Application.Interfaces;
using LinuxMadeSane.Core.Abstractions;
using LinuxMadeSane.Core.Enums;
using LinuxMadeSane.Core.Models;
using LinuxMadeSane.Infrastructure.Services.SshForwards;
using Microsoft.Extensions.Caching.Memory;

namespace LinuxMadeSane.Web.Services.Virtualisation;

public sealed record GuestHost(Guid Id, string Name, string Address, int Port, bool Terminal, bool Desktop);
internal sealed record GuestLogin(Guid GuestId, Guid Administrator, string Address, int Port, string HostKey, GuestHost[] Hosts);
public sealed record GuestServiceDraft(Guid GuestId, string Name, string Address, Guid Administrator)
{
    public string Marker => $"LMS virtual machine {GuestId:D}";
    public void Prepare(EdgeGatewayRouteEditor editor)
    {
        editor.VirtualMachineId = GuestId;
        editor.DisplayName = Name;
        editor.TargetHost = Address;
        editor.TargetPort = 443;
        editor.TargetScheme = EdgeGatewayTargetScheme.Https;
        editor.AuthMode = EdgeGatewayAuthMode.RequireMfa;
        editor.SkipUpstreamTlsVerification = false;
        editor.Enabled = false;
        editor.Notes = Marker;
    }

    public void Validate(EdgeGatewayRouteEditor editor)
    {
        if (editor.Id.HasValue || editor.VirtualMachineId != GuestId || editor.TargetHost != Address || editor.TargetPort is < 1 or > 65535 or 22 ||
            editor.TargetScheme is not (EdgeGatewayTargetScheme.Http or EdgeGatewayTargetScheme.Https))
            throw new InvalidOperationException("Choose an HTTP or HTTPS service on the selected machine. SSH cannot be published here.");
        if (!editor.Enabled || editor.AuthMode is not (EdgeGatewayAuthMode.RequireLogin or
            EdgeGatewayAuthMode.RequireMfa or EdgeGatewayAuthMode.RequirePasskey) ||
            editor.TargetScheme == EdgeGatewayTargetScheme.Https && editor.SkipUpstreamTlsVerification)
            throw new InvalidOperationException("Enable this service, require an LMS sign-in and keep HTTPS certificate checks on.");
    }
}

// A guest-agent address alone cannot claim a saved server or a publication target.
// Re-read the libvirt lease on each action. A lease still does not prove SSH identity.
public sealed class GuestConnections(ILinuxCommandRunner runner, IHostAdministrationContext access,
    IManagedHostService hosts, SshForwardStore trust, IEdgeGatewayStore routes, IMemoryCache cache)
{
    public const string Fragment = "#vm-service-";
    private static readonly IPNetwork[] Private = [IPNetwork.Parse("10.0.0.0/8"),
        IPNetwork.Parse("192.168.0.0/16"), IPNetwork.Parse("172.16.0.0/12")];

    private Task<Guid> ActorAsync(CancellationToken token) => VirtualOperations.RequireAdministrator(access, token);

    public async Task<string[]> LinkedRouteNamesAsync(Guid guestId, CancellationToken token)
    {
        var actor = await ActorAsync(token);
        var saved = await routes.ListRoutesAsync(token);
        if (await ActorAsync(token) != actor) throw new UnauthorizedAccessException();
        return saved.Where(r => r.VirtualMachineId == guestId || r.VirtualMachineId == null &&
                r.Notes?.Split('\n').Any(line => line.Trim() == $"LMS virtual machine {guestId:D}") == true)
            .Select(r => r.Hostname).ToArray();
    }

    internal static string[] LeaseAddresses(string output, IEnumerable<IPAddress> local, HashSet<string> adapters)
    {
        var onHost = local.ToHashSet();
        return output.Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(line => line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
            .Where(parts => parts.Length == 4 && adapters.Contains(parts[1]) && parts[^2] is "ipv4" or "ipv6")
            .Select(parts => IPAddress.TryParse(parts[^1].Split('/')[0], out var ip) ? ip : null)
            .OfType<IPAddress>()
            .Where(ip => !onHost.Contains(ip) && !ip.IsIPv4MappedToIPv6 &&
                (ip.IsIPv6UniqueLocal && ip.ScopeId == 0 || Private.Any(net => net.Contains(ip))))
            .Select(ip => ip.ToString()).Distinct().Take(32).ToArray();
    }

    public async Task<string[]> LeasesAsync(Guid guestId, CancellationToken token)
    {
        var actor = await ActorAsync(token);
        var result = await ManagedLeasesAsync(runner, guestId, token);
        if (await ActorAsync(token) != actor) throw new UnauthorizedAccessException();
        return result;
    }

    internal static async Task<string[]> ManagedLeasesAsync(ILinuxCommandRunner runner, Guid guestId, CancellationToken token)
    {
        var command = new VirtualCommand(runner, token);
        var xml = InventoryReader.Xml(await command.Run("virsh",
            ["--readonly", "--connect", "qemu:///system", "dumpxml", guestId.ToString()],
            "Check virtual machine identity", 5));
        if (guestId == Guid.Empty || xml?.Name != "domain" || xml.Element("uuid")?.Value != guestId.ToString() ||
            xml.Element("metadata")?.Element(XName.Get("managed", "urn:linuxmadesane:virtualisation:1")) == null)
            throw new InvalidOperationException("Select a running machine managed by LMS.");
        var adapters = xml.Element("devices")?.Elements("interface")
            .Where(i => (string?)i.Attribute("type") == "network" && i.Element("filterref") == null)
            .Select(i => (string?)i.Element("mac")?.Attribute("address")).OfType<string>()
            .Where(m => m.Length == 17).ToHashSet(StringComparer.OrdinalIgnoreCase) ?? [];
        if (adapters.Count == 0) return [];
        var leases = await command.Run("virsh",
            ["--readonly", "--connect", "qemu:///system", "domifaddr", guestId.ToString(), "--source", "lease"],
            "Check virtual machine DHCP leases", 5);
        return LeaseAddresses(leases, NetworkInterface.GetAllNetworkInterfaces()
            .SelectMany(n => n.GetIPProperties().UnicastAddresses).Select(a => a.Address), adapters);
    }

    private async Task<Guid> VerifyAsync(Guid guestId, string address, CancellationToken token)
    {
        var actor = await ActorAsync(token);
        if (!(await LeasesAsync(guestId, token)).Contains(address))
            throw new InvalidOperationException("This machine’s address changed. Refresh and check it in the console.");
        if (await ActorAsync(token) != actor) throw new UnauthorizedAccessException();
        return actor;
    }

    public async Task<string> ReadKeyAsync(Guid guestId, string address, CancellationToken token)
    {
        var actor = await VerifyAsync(guestId, address, token);
        var key = await GuestIdentity.ReadAsync(guestId, new VirtualCommand(runner, CancellationToken.None));
        if (actor != await VerifyAsync(guestId, address, token)) throw new UnauthorizedAccessException();
        return key;
    }

    internal async Task<GuestLogin> ConfirmKeyAsync(Guid guestId, string address, int port, string key, CancellationToken token)
    {
        var actor = await VerifyAsync(guestId, address, token);
        await trust.ConfirmConsoleKeyAsync(IPAddress.Parse(address), port, key, token);
        var saved = await hosts.ListHostsAsync(token);
        if (await ActorAsync(token) != actor) throw new UnauthorizedAccessException();
        var matches = saved.Where(h => h.Hostname == address && h.Port == port && !ManagedHostCapabilities.Describe(h).IsLocalLmsHost)
            .Select(h => new GuestHost(h.Id, h.Name, h.Hostname, h.Port, ManagedHostCapabilities.SupportsTerminal(h),
                ManagedHostCapabilities.IsLmsHost(h))).ToArray();
        return new GuestLogin(guestId, actor, address, port, key, matches);
    }

    // The saved VM marker is only a hint. Check the live lease, read the key
    // over the guest agent and compare to existing trust without adding keys.
    internal async Task<GuestLogin?> FindLoginAsync(Guid guestId, string address, CancellationToken token)
    {
        var actor = await ActorAsync(token);
        var saved = (await hosts.ListHostsAsync(token))
            .Where(h => h.Hostname == address && h.Description == $"LMS virtual machine {guestId:D}" &&
                !ManagedHostCapabilities.Describe(h).IsLocalLmsHost)
            .OrderByDescending(h => h.Port == 22).ToArray();
        if (saved.Length == 0) return null;
        var port = saved[0].Port;
        var key = await ReadKeyAsync(guestId, address, token);
        if (!await trust.HasConsoleKeyAsync(IPAddress.Parse(address), port, key, token)) return null;
        if (await ActorAsync(token) != actor) throw new UnauthorizedAccessException();
        var matches = saved.Where(h => h.Port == port)
            .Select(h => new GuestHost(h.Id, h.Name, h.Hostname, h.Port, ManagedHostCapabilities.SupportsTerminal(h),
                ManagedHostCapabilities.IsLmsHost(h))).ToArray();
        return new GuestLogin(guestId, actor, address, port, key, matches);
    }

    // Form edits may arrive while a login is in flight. Only persist the exact
    // endpoint and credentials tested, even if the user changes the form.
    internal static ManagedHostEditor Capture(GuestLogin login, ManagedHostEditor editor)
    {
        if (editor.Id.HasValue || editor.Hostname != login.Address || editor.Port != login.Port ||
            editor.HostKind != ManagedHostKind.SshHost || string.IsNullOrWhiteSpace(editor.Username))
            throw new InvalidOperationException("Use the confirmed SSH address and port and enter the guest username.");
        return new ManagedHostEditor
        {
            Name = editor.Name, Hostname = login.Address, Port = login.Port, Username = editor.Username,
            Description = $"LMS virtual machine {login.GuestId:D}", DefaultWorkingDirectory = editor.DefaultWorkingDirectory,
            Environment = editor.Environment, Platform = editor.Platform, OperatingStatus = editor.OperatingStatus,
            PrimaryAuthenticationType = editor.PrimaryAuthenticationType, Password = editor.Password,
            PrivateKey = editor.PrivateKey, PrivateKeyPassphrase = editor.PrivateKeyPassphrase,
            KeyExchangePolicy = editor.KeyExchangePolicy, UseTmux = editor.UseTmux
        };
    }

    private async Task ValidateLoginAsync(GuestLogin login, CancellationToken token)
    {
        if (await VerifyAsync(login.GuestId, login.Address, token) != login.Administrator)
            throw new UnauthorizedAccessException();
        if (!await trust.HasConsoleKeyAsync(IPAddress.Parse(login.Address), login.Port, login.HostKey, token))
            throw new InvalidOperationException("The saved SSH identity was removed. Check connections again.");
        if (await ActorAsync(token) != login.Administrator) throw new UnauthorizedAccessException();
    }

    internal async Task<HostConnectionTestResult> TestLoginAsync(GuestLogin login, ManagedHostEditor editor, CancellationToken token)
    {
        var candidate = Capture(login, editor);
        await ValidateLoginAsync(login, token);
        return await hosts.TestConnectionAsync(candidate, token);
    }

    internal async Task<GuestHost> AddHostAsync(GuestLogin login, ManagedHostEditor editor, CancellationToken token)
    {
        var candidate = Capture(login, editor);
        await ValidateLoginAsync(login, token);
        var test = await hosts.TestConnectionAsync(candidate, token);
        if (test.Status != ConnectionTestStatus.Succeeded)
            throw new InvalidOperationException($"Host not saved. {test.Summary} Check the guest username and SSH credentials.");
        await ValidateLoginAsync(login, token);
        var id = await hosts.SaveHostAsync(candidate, token);
        return new GuestHost(id, candidate.Name.Trim(), login.Address, login.Port, true, false);
    }

    public async Task<string> DraftAsync(GuestInfo guest, string address, CancellationToken token)
    {
        var actor = await VerifyAsync(guest.Id, address, token);
        var key = Fragment + Guid.NewGuid().ToString("N");
        cache.Set(key, new GuestServiceDraft(guest.Id, guest.Name, address, actor), TimeSpan.FromMinutes(5));
        return "/edge-gateway" + key;
    }

    public async Task<GuestServiceDraft> ResolveAsync(string fragment, CancellationToken token)
    {
        if (!fragment.StartsWith(Fragment, StringComparison.Ordinal) ||
            !cache.TryGetValue<GuestServiceDraft>(fragment, out var draft) || draft == null ||
            await ActorAsync(token) != draft.Administrator ||
            await VerifyAsync(draft.GuestId, draft.Address, token) != draft.Administrator)
            throw new InvalidOperationException("This service draft is unavailable. Start again in Virtualisation.");
        return draft;
    }

    public void Discard(string fragment)
    {
        if (fragment.StartsWith(Fragment, StringComparison.Ordinal)) cache.Remove(fragment);
    }
}
