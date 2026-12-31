// Copyright (c) 2026 LMS Developer. See LICENSE.md.
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace LinuxMadeSane.Web.Services;

internal static class CeFeedback
{
    internal static readonly string BuildId = ReadBuildId();

    private static string ReadBuildId()
    {
        try
        {
            var file = new FileInfo(Path.Combine(AppContext.BaseDirectory, "build.json"));
            if (file.Exists && file.Length <= 16384)
            {
                using var document = JsonDocument.Parse(File.ReadAllBytes(file.FullName));
                if (document.RootElement.TryGetProperty("buildId", out var value) && value.ValueKind == JsonValueKind.String &&
                    value.GetString() is string id && Regex.IsMatch(id, @"\A[a-f0-9]{32}\z")) return id;
            }
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException) { }
        return "unknown";
    }

    private static string Distribution()
    {
        // Avoid the host-specific parts of OSDescription and uname.
        try
        {
            var id = File.ReadLines("/etc/os-release").FirstOrDefault(x => x.StartsWith("ID=", StringComparison.Ordinal))?[3..].Trim('"');
            return id is "ubuntu" or "debian" or "fedora" or "arch" or "alpine" or "rocky" or "rhel" or
                "opensuse-leap" or "opensuse-tumbleweed" or "centos" or "linuxmint" or "raspbian" or "almalinux" ? id : "Linux (please specify)";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return "Linux (please specify)"; }
    }

    internal static string Draft(string version)
    {
        if (!ApplicationUpdateVersionComparer.IsDateVersion(version)) return "";
        return $"""
            LMS CE {version} · Preview · build {BuildId}
            {Distribution()} · {RuntimeInformation.ProcessArchitecture} · .NET {Environment.Version}

            Issue

            Steps to reproduce

            Expected result

            Actual result
            """;
    }
}
