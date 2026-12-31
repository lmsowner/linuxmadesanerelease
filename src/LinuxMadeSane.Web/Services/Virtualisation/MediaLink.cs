// Copyright (c) 2026 LMS Developer. See LICENSE.md.
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;
using LinuxMadeSane.Infrastructure.Services;

namespace LinuxMadeSane.Web.Services.Virtualisation;

public sealed record MediaLink(string Url, string Sha256, string Kind = "auto")
{
    internal bool FromPicker { get; init; }
    public override string ToString() => "Custom installation media";
}

// Import traffic uses CE's identity. No URL, cookies or credentials are passed to a privileged command.
internal static class MediaSource
{
    internal static Uri Validate(string text)
    {
        if (text.Length is > 0 and <= 4096 && !text.Any(c => char.IsControl(c) || char.IsWhiteSpace(c) || c is '\\' or '#') &&
            Uri.TryCreate(text, UriKind.Absolute, out var url) && url.Scheme == Uri.UriSchemeHttps &&
            url.IsDefaultPort && url.UserInfo.Length == 0 && !url.IsLoopback &&
            url.HostNameType == UriHostNameType.Dns && DirectLmsConnect.IsPublishedName(url.IdnHost) &&
            !url.IdnHost.TrimEnd('.').EndsWith(".local", StringComparison.OrdinalIgnoreCase))
            return url;
        throw new InvalidOperationException("Use a direct HTTPS link on a public download site, without a username or password.");
    }

    internal static bool Public(IPAddress[] addresses, IEnumerable<IPAddress> local)
    {
        var own = local.Select(ip => ip.MapToIPv6()).ToHashSet();
        return addresses.Length != 0 && addresses.All(ip => NetworkThreatFeed.PublicHost(ip.ToString()) && !own.Contains(ip.MapToIPv6()));
    }

    private static readonly HttpClient Client = new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false, UseProxy = false, UseCookies = false, ConnectTimeout = TimeSpan.FromSeconds(15),
        PooledConnectionLifetime = TimeSpan.Zero,
        ConnectCallback = async (ctx, token) =>
        {
            var ips = await Dns.GetHostAddressesAsync(ctx.DnsEndPoint.Host, token);
            var local = NetworkInterface.GetAllNetworkInterfaces().SelectMany(n => n.GetIPProperties().UnicastAddresses).Select(a => a.Address);
            if (ctx.DnsEndPoint.Port != 443 || !Public(ips, local)) throw new HttpRequestException();
            var socket = new Socket(SocketType.Stream, ProtocolType.Tcp);
            try
            {
                await socket.ConnectAsync(ips, 443, token);
                return new NetworkStream(socket, ownsSocket: true);
            }
            catch { socket.Dispose(); throw; }
        }
    }) { Timeout = Timeout.InfiniteTimeSpan };

    internal static Task<HttpResponseMessage> OpenGuideAsync(CancellationToken token) =>
        Client.GetAsync(LinuxGuide.Directory, HttpCompletionOption.ResponseHeadersRead, token);

    internal static async Task FetchAsync(Uri url, Stream output, long limit, Action<string>? progress,
        CancellationToken token, HttpClient? client = null, bool followRedirects = true)
    {
        for (int hop = 0; hop <= 4; hop++)
        {
            Validate(url.AbsoluteUri);
            using var response = await (client ?? Client).GetAsync(url, HttpCompletionOption.ResponseHeadersRead, token);
            if ((int)response.StatusCode is 301 or 302 or 303 or 307 or 308 && response.Headers.Location is { } next)
            {
                if (!followRedirects) throw new InvalidOperationException("Use a direct checksum link.");
                url = new Uri(url, next);
                continue;
            }
            var length = response.Content.Headers.ContentLength;
            if (response.StatusCode != HttpStatusCode.OK || length > limit || response.Content.Headers.ContentEncoding.Count > 0 ||
                response.Content.Headers.ContentType?.MediaType is "text/html" or "application/xhtml+xml")
                throw new InvalidOperationException("The site did not return a usable file. Check the direct link, file size and expiry.");
            await using var source = await response.Content.ReadAsStreamAsync(token);
            byte[] buffer = new byte[65536];
            long total = 0, nextReport = 0;
            while (await source.ReadAsync(buffer, token) is > 0 and var count)
            {
                total += count;
                if (total > limit) throw new InvalidOperationException("This file exceeds the review limit.");
                await output.WriteAsync(buffer.AsMemory(0, count), token);
                if (progress != null && Environment.TickCount64 >= nextReport)
                {
                    nextReport = Environment.TickCount64 + 5000;
                    progress($"Receiving image · {total >> 20} MiB" + (length.HasValue ? $" of {length.Value >> 20} MiB" : ""));
                }
            }
            if (total == 0 || length.HasValue && total != length) throw new InvalidOperationException("The transfer was incomplete.");
            return;
        }
        throw new InvalidOperationException("Too many redirects. Use the final image link.");
    }

    internal static string? Digest(string content, string file, bool individual)
    {
        var lines = content.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (individual && lines.Length == 1 && Regex.IsMatch(lines[0], @"\A[a-fA-F0-9]{64}\z")) return lines[0];
        var hits = lines.Where(l => l.Length == file.Length + 66 && l[64] == ' ' && l[65] is '*' or ' ' &&
            l[66..] == file && Regex.IsMatch(l[..64], @"\A[a-fA-F0-9]{64}\z")).ToArray();
        return hits.Length == 1 ? hits[0][..64] : null;
    }

    // Only look up small publisher checksum files on explicit review, never the image.
    internal static async Task<string> LookupAsync(Uri url, CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(12));
        if (url.Query.Length == 0)
        {
            var file = url.Segments[^1];
            foreach (var name in new[] { file + ".sha256", "SHA256SUMS", "sha256sum.txt" })
            {
                try
                {
                    using var data = new MemoryStream();
                    await FetchAsync(new Uri(url, name), data, 256 * 1024, null, timeout.Token, followRedirects: false);
                    if (Digest(Encoding.UTF8.GetString(data.ToArray()), file, name.EndsWith(".sha256")) is { } value) return value;
                }
                catch (Exception e) when (e is HttpRequestException or IOException or InvalidOperationException ||
                    e is OperationCanceledException && !token.IsCancellationRequested) { }
            }
        }
        throw new InvalidOperationException("LMS couldn’t find a matching checksum. Paste the publisher’s SHA-256 under Verification and try again.");
    }
}
