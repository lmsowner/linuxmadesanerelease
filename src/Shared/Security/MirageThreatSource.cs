// Copyright (c) 2026 LMS Developer. All rights reserved.
// Applicable licence and release scope: see LICENSE.md for details.

// Copyright (c) 2026 LMS Developer. All rights reserved.
using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using LinuxMadeSane.Connect.Protocol.Models;
using Microsoft.VisualBasic.FileIO;

namespace LinuxMadeSane.Infrastructure.Services;

internal static class MirageThreatSource
{
    internal const string Provider = "OffSeq Mirage";
    private const string Url = "https://feeds.offseq.com/mirage-feed/latest/attackers-7d.csv";
    internal const int MaxBytes = 8 * 1024 * 1024;
    private static readonly HttpClient Client = new(new HttpClientHandler { AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(30) };
    private static readonly IPNetwork[] Reserved = ("0.0.0.0/8 10.0.0.0/8 100.64.0.0/10 127.0.0.0/8 169.254.0.0/16 172.16.0.0/12 192.0.0.0/24 192.0.2.0/24 192.88.99.0/24 192.168.0.0/16 198.18.0.0/15 198.51.100.0/24 203.0.113.0/24 224.0.0.0/4 240.0.0.0/4 2001::/23 2001:db8::/32 2002::/16 3fff::/20").Split(' ').Select(IPNetwork.Parse).ToArray();
    internal static bool PublicNetwork(string value, out IPNetwork network, bool addressList = false)
    {
        network = default;
        if (string.IsNullOrWhiteSpace(value) || value.Length > 54) return false;
        var address = value.Split('/')[0];
        if (value.Contains('%') || !IPAddress.TryParse(address, out var ip) || !ip.ToString().Equals(address, StringComparison.OrdinalIgnoreCase)) return false;
        var ipv4 = ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork;
        if (!ipv4 && !IPNetwork.Parse("2000::/3").Contains(ip)) return false;
        return IPNetwork.TryParse(value.Contains('/') ? value : value + (ipv4 ? "/32" : "/128"), out network)
            && network.PrefixLength >= (addressList ? (ipv4 ? 8 : 24) : (ipv4 ? 24 : 64))
            && !Reserved.Any(n => n.Contains(ip)) && !OverlapsReserved(network);
    }
    private static bool OverlapsReserved(IPNetwork network) => Reserved.Any(n => network.Contains(n.BaseAddress));
    internal static ThreatIndicator[] Parse(string csv, long now)
    {
        using var reader = new TextFieldParser(new StringReader(csv)) { TextFieldType = FieldType.Delimited, HasFieldsEnclosedInQuotes = true };
        reader.SetDelimiters(",");
        var header = reader.ReadFields() ?? throw new InvalidDataException("Missing feed header.");
        var columns = header.Select((name, i) => (name, i)).ToDictionary(x => x.name, x => x.i);
        foreach (var name in new[] { "ip", "first_seen", "last_seen", "tags", "cves", "confidence" })
            if (!columns.ContainsKey(name)) throw new InvalidDataException("Unexpected feed format.");
        var indicators = new Dictionary<string, ThreatIndicator>();
        int rows = 0, invalid = 0;
        while (!reader.EndOfData)
        {
            var fields = reader.ReadFields();
            if (++rows > 50000) throw new InvalidDataException("Too many feed records.");
            if (fields == null || fields.Length != header.Length || fields.Any(f => f.Length > 4096)) { invalid++; continue; }
            string Get(string key) => fields[columns[key]];
            if (!PublicNetwork(Get("ip"), out var net) || !Timestamp(Get("first_seen"), out var first) || !Timestamp(Get("last_seen"), out var last) ||
                first > last || last > now + 300 || !int.TryParse(Get("confidence"), NumberStyles.None, CultureInfo.InvariantCulture, out var score) || score is < 0 or > 100)
            { invalid++; continue; }
            var cves = Get("cves").Split(';', StringSplitOptions.RemoveEmptyEntries).Distinct().ToArray();
            if (cves.Length > 32 || cves.Any(c => !Regex.IsMatch(c, @"^CVE-[0-9]{4}-[0-9]{4,10}$"))) { invalid++; continue; }
            if (last + 7 * 86400 <= now) continue;
            var tags = Get("tags").Split(';', StringSplitOptions.RemoveEmptyEntries);
            var shared = tags.Length == 0 || tags.Any(t => t is "cgnat" or "vpn-exit" or "tor-exit" or "research-scanner") ||
                tags.All(t => t is "web-scan" or "vpn-bruteforce" or "web-exploit") && cves.Length == 0;
            var key = net.ToString();
            var confirmed = cves.Length > 0 || tags.Any(t => t is "shell-commands" or "db-ransom" or "ssh-bruteforce" or "db-bruteforce" or "vnc-bruteforce" or "mail-bruteforce" or "telnet-bruteforce" or "sip-fraud");
            var item = new ThreatIndicator(key, Provider, "Honeypot activity", shared ? Math.Min(70, score) : score, first, last, last + 7 * 86400, cves, score >= 85 && !shared && confirmed);
            if (!indicators.TryGetValue(key, out var prior) || prior.Last < last) indicators[key] = item;
        }
        if (indicators.Count == 0 || invalid * 100 > rows) throw new InvalidDataException("Empty or malformed snapshot.");
        return indicators.Values.ToArray();
    }
    private static bool Timestamp(string text, out long seconds)
    {
        var ok = DateTimeOffset.TryParseExact(text, "yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var date);
        seconds = date.ToUnixTimeSeconds(); return ok;
    }
    internal static async Task<ThreatFeedSnapshot> RefreshAsync(ThreatFeedSnapshot previous, long now, CancellationToken ct, HttpClient? client = null)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, Url);
            if (previous.ETag != null) request.Headers.TryAddWithoutValidation("If-None-Match", previous.ETag);
            request.Headers.IfModifiedSince = previous.Modified;
            using var response = await (client ?? Client).SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
            if (response.StatusCode == HttpStatusCode.NotModified && previous.Success > 0)
                return previous with { Checked = now, Success = now, Health = "Current", Indicators = previous.Indicators.Where(i => i.Expires > now).ToArray() };
            response.EnsureSuccessStatusCode();
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct); timeout.CancelAfter(TimeSpan.FromSeconds(30));
            await response.Content.LoadIntoBufferAsync(MaxBytes, timeout.Token);
            var data = Parse(new UTF8Encoding(false, true).GetString(await response.Content.ReadAsByteArrayAsync(timeout.Token)), now);
            if (previous.Indicators.Length >= 100 && data.Length * 10 < previous.Indicators.Count(i => i.Expires > now))
                throw new InvalidDataException("Snapshot unexpectedly small.");
            return new(now, now, "Current", response.Headers.ETag?.ToString(), response.Content.Headers.LastModified, data);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            return previous with { Checked = now, Health = "Refresh failed: " + ex.GetType().Name, Indicators = previous.Indicators.Where(i => i.Expires > now).ToArray() };
        }
    }
}
