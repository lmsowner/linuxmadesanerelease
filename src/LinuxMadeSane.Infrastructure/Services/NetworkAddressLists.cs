// Copyright (c) 2026 LMS Developer. All rights reserved.
// Applicable licence and release scope: see LICENSE.md for details.

// Copyright (c) 2026 LMS Developer. All rights reserved.
using Notice = LinuxMadeSane.Infrastructure.Services.Notifications.Activity;
using NotificationEvents = LinuxMadeSane.Infrastructure.Services.Notifications.NotificationEvents;
using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using LinuxMadeSane.Core.Abstractions;
using LinuxMadeSane.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using System.Text.Json;

namespace LinuxMadeSane.Infrastructure.Services;

public sealed record NetworkAddressList(string Name, string[] Addresses, string[] Imported, string? Url,
    DateTimeOffset? ImportedAt, string Inbound, string Outbound, string Forwarded, Guid Revision)
{
    public Guid? ScheduleId { get; init; }
    public string[] Countries { get; init; } = [];
    public string[] Continents { get; init; } = [];
    public string[] GeographicNetworks { get; init; } = [];
    [System.Text.Json.Serialization.JsonIgnore]
    public bool HasGeography => Countries.Length != 0 || Continents.Length != 0;
    [System.Text.Json.Serialization.JsonIgnore]
    public bool HasSource => Url != null || HasGeography;
    // Read the original setting until its daily scheduler entry has been installed.
    public bool RefreshDaily { get; init; }
    [System.Text.Json.Serialization.JsonIgnore]
    public IEnumerable<string> Members => Addresses.Concat(Imported).Concat(GeographicNetworks).Distinct();
    public bool HasRules => Inbound != "Off" || Outbound != "Off" || Forwarded != "Off";
    public bool Blocks => Inbound == "Block" || Outbound == "Block" || Forwarded == "Block";
}

public sealed class NetworkAddressLists(LinuxMadeSaneDbContext db, IMemoryCache cache,
    NotificationEvents? notices = null) : INetworkAddressLists
{
    internal const string Key = "network:address-lists:v1";
    private const int MaxRows = 32768;
    private const int MaxBytes = 4 * 1024 * 1024;
    private static readonly HttpClient Client = new(new SocketsHttpHandler {
        AllowAutoRedirect = false, UseProxy = false, UseCookies = false,
        ConnectCallback = async (context, ct) => {
            var ips = await Dns.GetHostAddressesAsync(context.DnsEndPoint.Host, ct);
            if (ips.Length == 0 || ips.Any(ip => !NetworkThreatFeed.PublicHost(ip.ToString())))
                throw new HttpRequestException("Feed hosts must resolve to public addresses.");
            var socket = new Socket(SocketType.Stream, ProtocolType.Tcp);
            try {
                await socket.ConnectAsync(ips, context.DnsEndPoint.Port, ct);
                return new NetworkStream(socket, ownsSocket:true);
            } catch { socket.Dispose(); throw; }
        }
    }) { Timeout = TimeSpan.FromSeconds(25) };

    public async Task<NetworkAddressList[]> ReadAsync(CancellationToken ct)
    {
        var json = await db.InfrastructureStates.AsNoTracking().Where(r => r.Key == Key).Select(r => r.Json).SingleOrDefaultAsync(ct);
        return json == null ? [] : JsonSerializer.Deserialize<NetworkAddressList[]>(json) ?? [];
    }
    public async Task<string[]> NamesAsync(CancellationToken ct) => (await ReadAsync(ct)).Select(r => r.Name).ToArray();

    public async Task<bool?> ContainsAsync(string name, IPAddress peer, CancellationToken ct)
    {
        var revision = await db.InfrastructureStates.AsNoTracking().Where(r=>r.Key==Key).Select(r=>(DateTimeOffset?)r.UpdatedAtUtc).SingleOrDefaultAsync(ct);
        if (revision == null) return null;
        var index = await cache.GetOrCreateAsync((Key, revision.Value), async entry => {
            entry.AbsoluteExpirationRelativeToNow = TimeSpan.FromSeconds(15);
            return (await ReadAsync(ct)).ToDictionary(l => l.Name, l => BuildIndex(l.Members));
        });
        if (index == null || !index.TryGetValue(name, out var nets)) return null;
        return Contains(nets, peer);
    }

    internal static Func<IPAddress,bool> Matcher(NetworkAddressList list)
    {
        var index = BuildIndex(list.Members);
        return peer => Contains(index, peer);
    }

    private static bool Contains(Dictionary<AddressFamily, Dictionary<int, HashSet<UInt128>>> nets, IPAddress peer)
    {
        if (peer.IsIPv4MappedToIPv6) peer = peer.MapToIPv4();
        var address = Number(peer);
        if (!nets.TryGetValue(peer.AddressFamily,out var indexByPrefix)) return false;
        return indexByPrefix.Any(group => group.Value.Contains(address >> group.Key));
    }

    internal static UInt128 Number(IPAddress address)
    {
        Span<byte> bytes = stackalloc byte[16];
        address.TryWriteBytes(bytes,out var written);
        return written == 4 ? BinaryPrimitives.ReadUInt32BigEndian(bytes) : BinaryPrimitives.ReadUInt128BigEndian(bytes);
    }

    // Cache prefix lookups so a request through Edge Gateway does work proportional
    // to the number of different prefix lengths, including for large Internet lists.
    private static Dictionary<AddressFamily, Dictionary<int,HashSet<UInt128>>> BuildIndex(IEnumerable<string> members)
    {
        return members.Select(IPNetwork.Parse).GroupBy(n=>n.BaseAddress.AddressFamily).ToDictionary(f=>f.Key,
            f=>f.GroupBy(n=>(f.Key==AddressFamily.InterNetwork ? 32 : 128)-n.PrefixLength)
                .ToDictionary(g=>g.Key,g=>g.Select(n=>Number(n.BaseAddress)>>g.Key).ToHashSet()));
    }
    internal async Task WriteAsync(NetworkAddressList[] lists, CancellationToken ct)
    {
        var json = JsonSerializer.Serialize(lists);
        await db.Database.ExecuteSqlInterpolatedAsync($"INSERT INTO infrastructure_state (Key,Json,UpdatedAtUtc) VALUES ({Key},{json},{DateTimeOffset.UtcNow}) ON CONFLICT(Key) DO UPDATE SET Json=excluded.Json, UpdatedAtUtc=excluded.UpdatedAtUtc",ct);
        notices?.Count(Notice.AddressList);
    }

    public static string[] Parse(string text, bool internet)
    {
        if (text.Length > MaxBytes) throw new InvalidOperationException("The list exceeds 4 MiB.");
        var entries = new HashSet<string>(StringComparer.Ordinal);
        using var reader = new StringReader(text);
        var number = 0;
        while (reader.ReadLine() is {} line)
        {
            number++;
            var comment = line.IndexOf('#');
            var entry = (comment < 0 ? line : line[..comment]).Trim();
            if (entry.Length == 0) continue;
            var host = entry.Split('/')[0];
            if (!IPAddress.TryParse(host,out var ip) || !ip.ToString().Equals(host,StringComparison.OrdinalIgnoreCase) ||
                ip.IsIPv4MappedToIPv6 || !NetworkThreatProtection.TryRange(entry,out var net) || net.PrefixLength == 0 ||
                internet && !MirageThreatSource.PublicNetwork(entry,out _,addressList:true))
                throw new InvalidOperationException($"Invalid or excessively broad network on line {number}.");
            entries.Add(net.ToString());
            if (entries.Count > MaxRows) throw new InvalidOperationException("The list exceeds 32,768 unique networks.");
        }
        return entries.Order(StringComparer.Ordinal).ToArray();
    }

    internal Func<CancellationToken, Task<byte[]>> DownloadGeography { get; init; } = ct =>
        FetchAsync(AddressListGeography.Source, (content, token) => content.ReadAsByteArrayAsync(token), ct);

    // Run downloads outside the firewall gate. SaveListAsync checks the revision
    // again inside the gate before applying either source or changing the task.
    internal async Task<NetworkAddressList> PrepareAsync(NetworkAddressList input, Guid expected, bool refresh, CancellationToken ct)
    {
        var countries = AddressListGeography.Normalize(input.Countries, false);
        var continents = AddressListGeography.Normalize(input.Continents, true);
        var list = input with { Countries = countries, Continents = continents, GeographicNetworks = [], Imported = [], ImportedAt = null };
        if (!list.HasSource) return list;

        var existing = expected == Guid.Empty ? null : (await ReadAsync(ct)).SingleOrDefault(l => l.Name == list.Name);
        if ((existing?.Revision ?? Guid.Empty) != expected)
            throw new InvalidOperationException("This list changed. Reload it before saving.");
        if (!refresh && existing != null && existing.Url == list.Url &&
            countries.SequenceEqual(existing.Countries) && continents.SequenceEqual(existing.Continents))
            return list with { Imported = existing.Imported, GeographicNetworks = existing.GeographicNetworks, ImportedAt = existing.ImportedAt };

        var imported = list.Url == null ? [] : await DownloadAsync(list.Url, ct);
        string[] networks = [];
        if (list.HasGeography)
        {
            try
            {
                var archive = await DownloadGeography(ct);
                networks = await Task.Run(() => AddressListGeography.Resolve(archive, countries, continents, ct), ct);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested && ex is HttpRequestException or OperationCanceledException)
            {
                throw new InvalidOperationException("Could not download the IPverse country list. No changes were applied.", ex);
            }
        }
        return list with { Imported = imported, GeographicNetworks = networks, ImportedAt = DateTimeOffset.UtcNow };
    }

    private static async Task<T> FetchAsync<T>(string url, Func<HttpContent, CancellationToken, Task<T>> read, CancellationToken ct)
    {
        if (url.Length > 2048 || !Uri.TryCreate(url, UriKind.Absolute,out var uri) || uri.Scheme != "https" ||
            uri.Port != 443 || uri.UserInfo.Length != 0 || uri.Fragment.Length != 0)
            throw new InvalidOperationException("Use a public HTTPS blocklist URL on port 443 without embedded credentials.");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(30));
        using var result = await Client.GetAsync(uri,HttpCompletionOption.ResponseHeadersRead,deadline.Token);
        result.EnsureSuccessStatusCode();
        await result.Content.LoadIntoBufferAsync(MaxBytes,deadline.Token);
        return await read(result.Content, deadline.Token);
    }

    public static async Task<string[]> DownloadAsync(string url, CancellationToken ct)
    {
        var entries = Parse(await FetchAsync(url, (content, token) => content.ReadAsStringAsync(token), ct), true);
        if (entries.Length == 0) throw new InvalidOperationException("The provider returned an empty list.");
        return entries;
    }
}
