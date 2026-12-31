// Copyright (c) 2026 LMS Developer. See LICENSE.md.
using System.Text.Json;
using LinuxMadeSane.Core.Models.Cloudflare;
using LinuxMadeSane.Infrastructure.Services;

namespace LinuxMadeSane.Tests;

public class DiscoveryCacheMemoryTests
{
    [Fact]
    public async Task PrivateCacheReadsLegacyJsonAndPreservesIconsWithoutExpandingBase64()
    {
        const string title = "Café \"test\"\n</script>\\";
        var icon = "data:image/png;base64," + new string('+', 227000);
        var endpoint = new LocalHttpServiceEndpoint("https://localhost", "https", "localhost",
            443, 200, title, null, FaviconDataUrl: icon);
        var legacy = JsonSerializer.Serialize(endpoint, new JsonSerializerOptions(JsonSerializerDefaults.Web)
        {
            WriteIndented = true
        });
        var options = LocalHttpServiceDiscoveryService.CacheJson;
        var loaded = JsonSerializer.Deserialize<LocalHttpServiceEndpoint>(legacy, options);
        Assert.Equal(endpoint, loaded);
        using var stream = new MemoryStream();
        await JsonSerializer.SerializeAsync(stream, loaded, options);
        Assert.InRange(stream.Length, icon.Length, icon.Length + 1024L);
        stream.Position = 0;
        Assert.Equal(endpoint, await JsonSerializer.DeserializeAsync<LocalHttpServiceEndpoint>(stream, JsonSerializerOptions.Web));
        Assert.DoesNotContain("</script>", JsonSerializer.Serialize(title, JsonSerializerOptions.Web));
    }
}
