// Copyright (c) 2026 LMS Developer. All rights reserved.
// Applicable licence and release scope: see LICENSE.md for details.

using LinuxMadeSane.Application.Contracts.HomeLab;

namespace LinuxMadeSane.Web.Components.Ui;

public sealed class ProxyClientSelection
{
    public string[] Addresses { get; private set; } = [];
    public bool Match { get; private set; } = true;
    public string Sources { get; set; } = "";
    public string[] Clients => Split(Sources);
    public bool Wildcard => Addresses.Contains(HomeLabProxySettings.AllIPv4);
    public IReadOnlyList<(string Name, string Address, string Network)> Interfaces { get; private set; } = [];
    public IEnumerable<UiIdentityTokenPickerItem> Devices => Interfaces.DistinctBy(n => n.Address)
        .Select(n => new UiIdentityTokenPickerItem(n.Address, $"{n.Name} · {n.Address}"));
    public IEnumerable<(string Name, string Network)> ClientNetworks => Interfaces
        .Select(n => (n.Name, Network: HomeLabProxySettings.ClientNetwork(n) ?? n.Network)).DistinctBy(n => n.Network);

    public void LoadInterfaces(bool includePublic = false)
    {
        Interfaces = HomeLabProxySettings.Interfaces(includePublic);
        Select(Addresses.Where(ip => ip == HomeLabProxySettings.AllIPv4 || Interfaces.Any(n => n.Address == ip)).ToArray());
    }

    public void Restore(string[] addresses, string[] clients, bool? match)
    {
        Addresses = addresses;
        Sources = string.Join(", ", clients);
        Match = match ?? clients.ToHashSet().SetEquals(HomeLabProxySettings.SuggestedSources(Interfaces, addresses));
    }

    public void Select(string[] addresses)
    {
        Addresses = addresses;
        SetMatching(Match);
    }

    public void SetMatching(bool enabled)
    {
        Match = enabled;
        if (Match && !Wildcard)
            Sources = string.Join(", ", HomeLabProxySettings.SuggestedSources(Interfaces, Addresses));
    }

    public void AddNetwork(string value)
    {
        if (!ClientNetworks.Any(n => n.Network == value)) return;
        SetMatching(false);
        Sources = string.Join(", ", Clients.Append(value).Distinct());
    }

    public static string[] Split(string value) => value.Split([',', ' ', '\n'], StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
}
