// Copyright (c) 2026 LMS Developer. See LICENSE.
using System.Text.Json;
using LinuxMadeSane.Core.Abstractions;
using LinuxMadeSane.PackageUsage;
using Microsoft.Extensions.Logging;

namespace LinuxMadeSane.Infrastructure.Services.Vulnerabilities;

// Local display only. No process names in scanner submissions or saved reports.
public sealed class PackageConsumers(ILinuxCommandRunner runner, ILogger<PackageConsumers> log)
{
    private readonly SemaphoreSlim gate = new(1);
    private Dictionary<string,string[]>? recent;
    private DateTimeOffset checkedAt;

    public async Task<(DateTimeOffset CheckedAt, string[]? Programs)> ReadAsync(string package, CancellationToken token)
    {
        await gate.WaitAsync(token);
        try
        {
            if (DateTimeOffset.UtcNow - checkedAt > TimeSpan.FromMinutes(1))
            {
                try
                {
                    var result = await PackageUsageCollector.CollectAsync(runner, token, consumersOnly: true);
                    recent = result?.Deserialize<Dictionary<string,string[]>>();
                    if (recent != null)
                    {
                        var labels = await Task.Run(ProgramLabels.Read, token);
                        foreach (var names in recent.Values)
                            for (int i = 0; i < names.Length; i++)
                                names[i] = ProgramLabels.Display(names[i], labels);
                    }
                }
                catch (Exception e) when (!token.IsCancellationRequested)
                {
                    log.LogWarning("Cannot identify package users ({Type})", e.GetType().Name);
                    recent = null;
                }
                checkedAt = DateTimeOffset.UtcNow;
            }
            return (checkedAt, recent?.GetValueOrDefault(package, []));
        }
        finally { gate.Release(); }
    }
}

// Use system-installed labels only. Never run the commands in a launcher or read user launchers.
internal static class ProgramLabels
{
    internal static Dictionary<string,string> Read()
    {
        var labels = new Dictionary<string,string>();
        foreach (var directory in new[]{"/usr/share/applications","/etc/xdg/autostart","/usr/lib/systemd/system","/usr/lib/systemd/user"})
        {
            try
            {
                bool service = directory.Contains("/systemd/");
                foreach (var path in Directory.EnumerateFiles(directory,service ? "*.service" : "*.desktop").Take(2048))
                {
                    try
                    {
                        var file = new FileInfo(path);
                        if (file.LinkTarget != null || file.Length > 65536) continue;
                        Add(labels,File.ReadLines(path).Take(512),service);
                    }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
        return labels;
    }

    internal static void Add(Dictionary<string,string> labels, IEnumerable<string> lines, bool service)
    {
        string name = "", command = "", section = "";
        foreach (var line in lines)
        {
            if (line.StartsWith('[')) section = line;
            if (section == (service ? "[Unit]" : "[Desktop Entry]") && line.StartsWith(service ? "Description=" : "Name=", StringComparison.Ordinal))
                name = line[(line.IndexOf('=')+1)..].Trim();
            if (section == (service ? "[Service]" : "[Desktop Entry]") && line.StartsWith(service ? "ExecStart=" : "Exec=",StringComparison.Ordinal))
                command = line[(line.IndexOf('=')+1)..].Trim().TrimStart('-');
        }
        if (name.Length is 0 or >120 || name.Any(char.IsControl) || name.Contains('%') || command.Length == 0) return;
        var path = command.Split(' ',2)[0].Trim('"');
        if (!path.StartsWith('/'))
        {
            if (service || path.Contains('/')) return;
            path = "/usr/bin/" + path;
        }
        // An interpreter or launcher can be shared by many unrelated apps.
        if (command.Contains(' ') && !command[(command.IndexOf(' ')+1)..].TrimStart().StartsWith('%')) return;
        if (labels.TryGetValue(path, out var other) && name != other) labels[path] = "";
        else labels.TryAdd(path,name);
    }

    internal static string Display(string value, Dictionary<string,string> labels)
    {
        int separator = value.IndexOf(':');
        if (separator < 0) return "program:Unknown program";
        var path = value[(separator+1)..];
        var executable = Path.GetFileName(path);
        var label = labels.GetValueOrDefault(path);
        return value[..(separator+1)] + (string.IsNullOrEmpty(label) || label == executable ? executable : $"{label} ({executable})");
    }
}
