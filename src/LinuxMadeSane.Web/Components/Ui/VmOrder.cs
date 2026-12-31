// Copyright (c) 2026 LMS Developer. See LICENSE.md.
using System.Globalization;
using System.Net;
using LinuxMadeSane.Web.Services.Virtualisation;

namespace LinuxMadeSane.Web.Components.Ui;

internal sealed class VmOrder
{
    internal enum Column { Name, State, System, Cpu, Memory, Disk, Address, Network }
    private static readonly StringComparer Natural = StringComparer.Create(CultureInfo.InvariantCulture,
        CompareOptions.NumericOrdering | CompareOptions.IgnoreCase);

    public Column Active { get; private set; } = Column.Name;
    public bool Descending { get; private set; }

    public void Select(Column column)
    {
        Descending = Active == column && !Descending;
        Active = column;
    }

    public static string? Address(GuestInfo guest) =>
        guest.Addresses.FirstOrDefault(a => !a.Contains(':')) ?? guest.Addresses.FirstOrDefault();

    private static string? AddressKey(GuestInfo guest) => IPAddress.TryParse(Address(guest), out var ip)
        ? Convert.ToHexString(ip.MapToIPv6().GetAddressBytes()) : null;

    public IEnumerable<GuestInfo> Rows(HostInventory host)
    {
        if (host.Guests.Length < 2) return host.Guests;
        IOrderedEnumerable<GuestInfo> By<T>(Func<GuestInfo, T> key, IComparer<T>? comparer = null) =>
            Descending ? host.Guests.OrderByDescending(key, comparer) : host.Guests.OrderBy(key, comparer);

        if (Active == Column.Name) return By(g => g.Name, Natural);
        var ordered = Active switch
        {
            Column.State => By(g => g.State, Natural),
            Column.System => By(g => g.Os, Natural),
            Column.Cpu => By(g => g.Vcpus),
            Column.Memory => By(g => g.MemoryMiB),
            Column.Disk => By(g => g.DiskGiB),
            Column.Network => By(g => VmAdapterPicker.Summary(host, g), Natural),
            Column.Address => Descending
                ? host.Guests.OrderBy(g => g.Addresses.Length == 0).ThenByDescending(AddressKey, StringComparer.Ordinal)
                : host.Guests.OrderBy(g => g.Addresses.Length == 0).ThenBy(AddressKey, StringComparer.Ordinal),
            _ => throw new InvalidOperationException()
        };
        return ordered.ThenBy(g => g.Name, Natural);
    }
}
