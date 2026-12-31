// Copyright (c) 2026 LMS Developer. See LICENSE.md.
using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace LinuxMadeSane.Web.Services.Virtualisation;

// One fixed, anonymous request after the user searches. Retain only recognised
// project IDs and labels, never HTML, third-party links or instructions.
internal sealed class LinuxGuide
{
    internal const string Directory = "https://linuxbasecamp.com/distros";
    internal sealed record Entry([property: JsonIgnore] string Slug, string Project, string Level, string? Release)
    {
        [JsonIgnore] internal bool Light { get; init; }
        [JsonIgnore] internal string[] Desktops { get; init; } = [];
        [JsonIgnore] internal string[] Uses { get; init; } = [];
    }
    private readonly OsDiscoveryCache.Lookups<int, Entry[]> cache = new(TimeProvider.System, 1, TimeSpan.FromHours(24));
    private long retryAt;

    // Join the original lookup only. A late label must never trigger more network traffic.
    internal Task<Entry[]>? PendingOrCached() => cache.InProgress(0) ??
        (cache.TryRead(0, out var rows) ? Task.FromResult(rows) : null);

    internal async Task<Entry[]> ReadAsync(CancellationToken token)
    {
        if (DateTime.UtcNow.Ticks < Interlocked.Read(ref retryAt)) return [];
        return await cache.GetAsync(0, false, async timeout =>
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(timeout);
            limit.CancelAfter(TimeSpan.FromSeconds(3));
            try
            {
                using var response = await MediaSource.OpenGuideAsync(limit.Token);
                if (response.StatusCode == System.Net.HttpStatusCode.OK && response.Content.Headers.ContentLength is not > 2_097_152)
                {
                    await response.Content.LoadIntoBufferAsync(2_097_152, limit.Token);
                    var entries = Parse(await response.Content.ReadAsStringAsync(limit.Token));
                    if (entries.Length > 0) return entries;
                }
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException or OperationCanceledException or
                InvalidOperationException or ArgumentException) { }
            Interlocked.Exchange(ref retryAt, DateTime.UtcNow.AddMinutes(10).Ticks);
            return [];
        }, entries => entries.Length > 0, token);
    }

    internal static Entry[] Parse(string html)
    {
        // The guide publishes its sorted directory as page data. Ignore all
        // prose, links and unknown labels. Older pages still have visible cards.
        const string marker = "data-page=\"";
        int offset = html.IndexOf(marker, StringComparison.Ordinal);
        if (offset >= 0)
        {
            offset += marker.Length;
            int end = html.IndexOf('"', offset);
            if (end > offset)
            {
                try
                {
                    using var page = JsonDocument.Parse(WebUtility.HtmlDecode(html[offset..end]));
                    var root = page.RootElement;
                    if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("props", out var props) &&
                        props.ValueKind == JsonValueKind.Object && props.TryGetProperty("distros", out var list) &&
                        list.ValueKind == JsonValueKind.Array)
                    {
                        var rows = ReadDirectory(list).DistinctBy(e => e.Slug).ToArray();
                        if (rows.Length > 0) return rows;
                    }
                }
                catch (JsonException) { }
            }
        }
        var entries = new Dictionary<string, Entry>();
        const string prefix = "href=\"/distros/";
        int start = 0;
        while ((start = html.IndexOf(prefix, start, StringComparison.Ordinal)) >= 0 && entries.Count < 100)
        {
            start += prefix.Length;
            var card = html.AsSpan(start, Math.Min(12000, html.Length - start));
            int quote = card.IndexOf('"');
            int end = card.IndexOf("</a>", StringComparison.Ordinal);
            if (quote is <= 0 or > 60 || end <= quote) continue;
            var slug = card[..quote].ToString();
            var project = LinuxProject.All.FirstOrDefault(p => p.Slug == slug);
            if (project == null) continue;
            card = card[..end];
            string? level = card.Contains(">Beginner<", StringComparison.Ordinal) ? "Beginner" :
                card.Contains(">Intermediate<", StringComparison.Ordinal) ? "Intermediate" :
                card.Contains(">Advanced<", StringComparison.Ordinal) ? "Advanced" : null;
            if (level == null) continue;
            string? release = card.Contains("Rolling release", StringComparison.Ordinal) ? "Rolling" :
                card.Contains(">LTS<", StringComparison.Ordinal) ? "LTS" :
                card.Contains(">Regular<", StringComparison.Ordinal) ? "Regular" : null;
            entries.TryAdd(slug, new(slug, project.Name, level, release));
        }
        return entries.Values.ToArray();
    }

    private static IEnumerable<Entry> ReadDirectory(JsonElement list)
    {
        foreach (var item in list.EnumerateArray().Take(100))
        {
            if (item.ValueKind != JsonValueKind.Object) continue;
            string? Field(string key) => item.TryGetProperty(key, out var field) &&
                field.ValueKind == JsonValueKind.String ? field.GetString() : null;
            var slug = Field("slug");
            var project = LinuxProject.All.FirstOrDefault(p => p.Slug == slug);
            var level = Field("difficulty_level") switch
            {
                "beginner" => "Beginner", "intermediate" => "Intermediate", "advanced" => "Advanced", _ => null
            };
            if (project == null || level == null) continue;
            var release = Field("release_model") switch
            {
                "lts" => "LTS", "rolling" => "Rolling", "regular" => "Regular", _ => null
            };
            yield return new(project.Slug, project.Name, level, release)
            {
                Light = item.TryGetProperty("hardware_requirements_low", out var low) && low.ValueKind == JsonValueKind.True,
                Desktops = item.TryGetProperty("desktop_environments", out var desktops) && desktops.ValueKind == JsonValueKind.Array
                    ? desktops.EnumerateArray().Take(24).Where(x => x.ValueKind == JsonValueKind.String)
                        .Select(x => DesktopSearch.Label(x.GetString())).OfType<string>().Distinct().ToArray()
                    : [],
                Uses = item.TryGetProperty("use_cases", out var uses) && uses.ValueKind == JsonValueKind.Array
                    ? uses.EnumerateArray().Take(10).Where(x => x.ValueKind == JsonValueKind.String)
                        .Select(x => x.GetString()!).Where(x => x is "desktop" or "server" or "gaming" or "security" or "development").ToArray()
                    : []
            };
        }
    }
}
