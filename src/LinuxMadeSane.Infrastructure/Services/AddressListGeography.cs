// Copyright (c) 2026 LMS Developer. All rights reserved.
// Applicable licence and release scope: see LICENSE.md for details.

// Copyright (c) 2026 LMS Developer. All rights reserved.
using System.Buffers.Binary;
using System.Formats.Tar;
using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;

namespace LinuxMadeSane.Infrastructure.Services;

/// <summary>Resolve a selection from one IPverse allocation snapshot, without client IP lookups.</summary>
public static class AddressListGeography
{
    internal const string Source = "https://codeload.github.com/ipverse/country-ip-blocks/tar.gz/refs/heads/master";
    public sealed record Continent(string Code, string Name, string Countries);
    public static IReadOnlyList<Continent> Continents { get; } =
    [
        new("AF", "Africa", "AO BF BI BJ BW CD CF CG CI CM CV DJ DZ EG EH ER ET GA GH GM GN GQ GW IO KE KM LR LS LY MA MG ML MR MU MW MZ NA NE NG RE RW SC SD SH SL SN SO SS ST SZ TD TF TG TN TZ UG YT ZA ZM ZW"),
        new("AN", "Antarctica", "AQ"),
        new("AS", "Asia", "AE AF AM AZ BD BH BN BT CN CY GE HK ID IL IN IQ IR JO JP KG KH KP KR KW KZ LA LB LK MM MN MO MV MY NP OM PH PK PS QA SA SG SY TH TJ TL TM TR TW UZ VN YE"),
        new("EU", "Europe", "AD AL AT AX BA BE BG BY CH CZ DE DK EE ES FI FO FR GB GG GI GR HR HU IE IM IS IT JE LI LT LU LV MC MD ME MK MT NL NO PL PT RO RS RU SE SI SJ SK SM UA VA"),
        new("NA", "North America", "AG AI AW BB BL BM BQ BS BZ CA CR CU CW DM DO GD GL GP GT HN HT JM KN KY LC MF MQ MS MX NI PA PM PR SV SX TC TT US VC VG VI"),
        new("OC", "Oceania", "AS AU CC CK CX FJ FM GU HM KI MH MP NC NF NR NU NZ PF PG PN PW SB TK TO TV UM VU WF WS"),
        new("SA", "South America", "AR BO BR BV CL CO EC FK GF GS GY PE PY SR UY VE"),
    ];

    // Territories without a separate delegation file. Include them in continent
    // imports if the provider adds them, but never require a nonexistent file.
    private static readonly HashSet<string> Unallocated = [ "BV", "CC", "CX", "EH", "GS", "HM", "PN", "SH", "SJ", "TF", "UM" ];
    private static readonly Dictionary<string, string[]> Groups = Continents.ToDictionary(c => c.Code, c => c.Countries.Split(' '));
    private static readonly HashSet<string> Countries = Groups.Values.SelectMany(c => c).ToHashSet();
    public static bool Available(string country) => Countries.Contains(country) && !Unallocated.Contains(country);

    internal static string[] Normalize(string[] codes, bool continents)
    {
        var selection = codes.Select(c => c.Trim().ToUpperInvariant()).Distinct().Order(StringComparer.Ordinal).ToArray();
        if (selection.Any(c => continents ? !Groups.ContainsKey(c) : !Available(c)))
            throw new InvalidOperationException("Choose a country or continent from the address list options.");
        return selection;
    }

    internal static string[] Resolve(byte[] archive, string[] countries, string[] continents, CancellationToken ct)
    {
        var wanted = countries.Concat(continents.SelectMany(c => Groups[c])).ToHashSet();
        try
        {
            // Never extract files to the host. Cap expansion independently of the HTTP limit.
            using var compressed = new GZipStream(new MemoryStream(archive), CompressionMode.Decompress);
            using var buffer = new MemoryStream();
            var chunk = new byte[65536];
            while (compressed.Read(chunk) is var count && count > 0)
            {
                ct.ThrowIfCancellationRequested();
                if (buffer.Length + count > 24 * 1024 * 1024) throw new InvalidDataException();
                buffer.Write(chunk, 0, count);
            }
            buffer.Position = 0;
            using var tar = new TarReader(buffer);
            var networks = new List<IPNetwork>();
            var seen = new HashSet<string>();
            int files = 0;
            while (tar.GetNextEntry() is { } file)
            {
                ct.ThrowIfCancellationRequested();
                if (++files > 2048) throw new InvalidDataException();
                var path = file.Name.Split('/');
                if (path is not ["country-ip-blocks-master", "country", { Length: 2 }, "aggregated.json"]) continue;
                var code = path[2].ToUpperInvariant();
                if (!wanted.Contains(code)) continue;
                if (!seen.Add(code) || file.EntryType != TarEntryType.RegularFile || file.Length > 2 * 1024 * 1024 || file.DataStream == null)
                    throw new InvalidDataException();

                var data = JsonSerializer.Deserialize<Allocation>(file.DataStream, JsonSerializerOptions.Web);
                if (data?.CountryCode != code || data.ExportMode != "aggregated" ||
                    data.Prefixes?.Ipv4 == null || data.Prefixes.Ipv6 == null) throw new InvalidDataException();
                var before = networks.Count;
                AddPrefixes(data.Prefixes.Ipv4, true, networks, ct);
                AddPrefixes(data.Prefixes.Ipv6, false, networks, ct);
                if (networks.Count == before) throw new InvalidDataException();
            }
            if (networks.Count == 0 || wanted.Any(c => Available(c) && !seen.Contains(c)))
                throw new InvalidDataException();
            return Compact(networks, ct);
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or JsonException or FormatException or OverflowException or ArgumentException)
        {
            throw new InvalidOperationException("IPverse returned incomplete or invalid country data. No changes were applied.", ex);
        }
    }

    private sealed record Allocation(string CountryCode, string ExportMode, Prefixes Prefixes);
    private sealed record Prefixes(string[] Ipv4, string[] Ipv6);

    private static void AddPrefixes(string[] values, bool ipv4, List<IPNetwork> networks, CancellationToken ct)
    {
        foreach (var value in values)
        {
            ct.ThrowIfCancellationRequested();
            // AS112 direct delegation falls within the special-use 2001::/23.
            if (!ipv4 && value == "2001:4:112::/48") continue;
            if (value is not { Length: > 0 and <= 54 } || !IPNetwork.TryParse(value, out var net) ||
                (net.BaseAddress.AddressFamily == AddressFamily.InterNetwork) != ipv4 ||
                net.PrefixLength < (ipv4 ? 6 : 16) || !StringComparer.OrdinalIgnoreCase.Equals(value, net.ToString()))
                throw new InvalidDataException();

            // Some delegations are broader than the public-feed safety floor.
            // Split those exactly before applying the same checks as HTTPS lists.
            var floor = ipv4 ? 8 : 24;
            int parts = 1 << Math.Max(0, floor - net.PrefixLength);
            if (networks.Count + parts > 400_000) throw new InvalidDataException();
            if (parts == 1) networks.Add(net);
            else
            {
                var bytes = net.BaseAddress.GetAddressBytes();
                for (int part = 0; part < parts; part++)
                {
                    networks.Add(new IPNetwork(new IPAddress(bytes), floor));
                    bytes[floor / 8 - 1]++;
                }
            }
        }
    }

    // Sorted sibling prefixes can be folded only when they cover the entire
    // parent. This preserves gaps, even between two countries on one continent.
    private static string[] Compact(List<IPNetwork> networks, CancellationToken ct)
    {
        var result = new List<string>();
        foreach (var ipv4 in new[] { true, false })
        {
            var bits = ipv4 ? 32 : 128;
            var floor = ipv4 ? 8 : 24;
            var stack = new Stack<(UInt128 Start, int Prefix)>();
            foreach (var block in networks.Where(n => (n.BaseAddress.AddressFamily == AddressFamily.InterNetwork) == ipv4)
                .Select(n => (Start: NetworkAddressLists.Number(n.BaseAddress), Prefix: n.PrefixLength))
                .OrderBy(n => n.Start).ThenBy(n => n.Prefix))
            {
                ct.ThrowIfCancellationRequested();
                var next = block;
                if (stack.TryPeek(out var last) && next.Start - last.Start < UInt128.One << (bits - last.Prefix))
                    continue;
                while (next.Prefix > floor && stack.TryPeek(out last) && last.Prefix == next.Prefix &&
                       (last.Start ^ next.Start) == UInt128.One << (bits - next.Prefix))
                {
                    stack.Pop();
                    next = (last.Start, next.Prefix - 1);
                }
                stack.Push(next);
            }
            var bytes = new byte[ipv4 ? 4 : 16];
            foreach (var (start, prefix) in stack.Reverse())
            {
                if (ipv4) BinaryPrimitives.WriteUInt32BigEndian(bytes, (uint)start);
                else BinaryPrimitives.WriteUInt128BigEndian(bytes, start);
                var network = $"{new IPAddress(bytes)}/{prefix}";
                if (!MirageThreatSource.PublicNetwork(network, out _, addressList: true)) throw new InvalidDataException();
                result.Add(network);
            }
        }
        return result.ToArray();
    }
}
