// Copyright (c) 2026 LMS Developer. See LICENSE.
using System.Text;
using System.Text.RegularExpressions;

namespace LinuxMadeSane.Web.Services;

// Read one local snapshot, without starting a command for every CVE. Keep only the requested package.
internal sealed record InstalledPackage(string? Version, string Source, string SourceVersion,
    string Description, string[] Dependents, bool Ambiguous = false)
{
    internal string Role { get; init; } = "";
    internal static InstalledPackage? Read(string name, CancellationToken token)
    {
        const string path = "/var/lib/dpkg/status";
        try
        {
            if (new FileInfo(path).Length > 64 * 1024 * 1024) return null;
            using var input = File.OpenText(path);
            return Parse(name, input, token);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    internal static InstalledPackage Parse(string name, TextReader input, CancellationToken token = default)
    {
        var dependents = new SortedSet<string>(StringComparer.Ordinal);
        var versions = new HashSet<string>();
        string source = "", sourceVersion = "", summary = "", section = "";
        var description = new StringBuilder();
        string? line;
        do
        {
            token.ThrowIfCancellationRequested();
            string package = "", version = "", origin = "";
            bool installed = false, requires = false, inDescription = false;
            while ((line = input.ReadLine()) is { Length: > 0 })
            {
                if (line[0] == ' ')
                {
                    if (inDescription && description.Length < 400)
                    {
                        if (line.Trim() == ".") inDescription = false;
                        else description.Append(line.AsSpan(0, Math.Min(line.Length,400)));
                    }
                    continue;
                }
                inDescription = false;
                if (line.StartsWith("Package: ")) package = line[9..];
                else if (line.StartsWith("Status: ")) installed = line.EndsWith(" ok installed",StringComparison.Ordinal);
                else if (package == name && line.StartsWith("Version: ")) version = line[9..];
                else if (package == name && line.StartsWith("Source: ")) origin = line[8..];
                else if (line.StartsWith("Depends: ") || line.StartsWith("Pre-Depends: "))
                {
                    if (!line.Contains(name, StringComparison.Ordinal)) continue;
                    foreach (var dependency in line[(line.IndexOf(':')+1)..].Split(','))
                    {
                        // Alternatives are not proof that a particular package is required.
                        if (!dependency.Contains('|') && dependency.Trim().Split(' ', ':')[0] == name) requires = true;
                    }
                }
                else if (package == name && line.StartsWith("Section: ")) section = line[9..].Split('/')[^1];
                else if (package == name && line.StartsWith("Description: "))
                {
                    summary = line[13..].Trim();
                    description.Clear();
                    inDescription = true;
                }
            }
            if (!installed || package.Length == 0) continue;
            if (package != name)
            {
                if (requires && dependents.Count < 12) dependents.Add(package);
                continue;
            }
            versions.Add(version);
            var parts = origin.Split(" (",2);
            source = parts[0].Length > 0 ? parts[0] : name;
            sourceVersion = parts.Length == 2 ? parts[1].TrimEnd(')') : version;
        } while (line != null);
        var role = section switch
        {
            "libs" => "This is a shared component. Other programs use it to do part of their work.",
            "net" => "This software helps programs communicate over a network.",
            "fonts" => "This provides fonts for displaying and printing text.",
            "graphics" => "This helps programs display or work with images.",
            "sound" => "This helps programs play or process audio.",
            "text" => "This helps programs work with text.",
            "mail" => "This helps programs handle email.",
            "kernel" => "Part of the operating system",
            "devel" or "libdevel" => "Tools for building software",
            "doc" => "Documentation",
            "admin" => "System administration tool",
            _ => ""
        };
        string detail = description.ToString().Trim();
        int end = detail.IndexOf(". ", StringComparison.Ordinal);
        if (end > 0) detail = detail[..(end+1)];
        if (detail.Length is < 22 or > 210 || !detail.EndsWith('.')) detail = summary;
        if (detail.Length > 210) detail = detail[..207]+"…";

        return new(versions.Count == 1 ? versions.Single() : null, source, sourceVersion,
            versions.Count == 0 ? "" : detail, dependents.ToArray(), versions.Count > 1) { Role = role };
    }
}

// Debian Policy 5.6.12. Compare numeric runs without converting them to fixed-width integers.
internal static partial class PackageVersion
{
    [GeneratedRegex(@"^(?:(?<epoch>[0-9]+):)?(?<main>[0-9][a-zA-Z0-9.+:~-]*?)(?:-(?<revision>[a-zA-Z0-9+.~]+))?\z",RegexOptions.NonBacktracking)]
    private static partial Regex Format();

    private static readonly string[] Parts = ["epoch","main","revision"];

    internal static int? Compare(string left, string right)
    {
        if (left.Length is 0 or >256 || right.Length is 0 or >256) return null;
        var a = Format().Match(left);
        var b = Format().Match(right);
        static bool Valid(Match m) => m.Success && (m.Groups["epoch"].Success || !m.Groups["main"].Value.Contains(':')) &&
            (m.Groups["revision"].Success || !m.Groups["main"].Value.Contains('-'));
        if (!Valid(a) || !Valid(b)) return null;
        foreach (string key in Parts)
        {
            var result = ComparePart(a.Groups[key].Success ? a.Groups[key].Value : "0",
                                     b.Groups[key].Success ? b.Groups[key].Value : "0");
            if (result != 0) return result;
        }
        return 0;
    }

    private static int Order(ReadOnlySpan<char> part) =>
        part.IsEmpty || char.IsAsciiDigit(part[0]) ? 0 : part[0] == '~' ? -1 :
        char.IsAsciiLetter(part[0]) ? part[0] : part[0]+256;

    private static int ComparePart(ReadOnlySpan<char> a, ReadOnlySpan<char> b)
    {
        while (!a.IsEmpty || !b.IsEmpty)
        {
            while (Order(a) != 0 || Order(b) != 0)
            {
                int diff = Order(a).CompareTo(Order(b));
                if (diff != 0) return diff;
                a = a[1..]; b = b[1..];
            }
            a = a.TrimStart('0'); b = b.TrimStart('0');
            int i=0, j=0;
            while (i<a.Length && char.IsAsciiDigit(a[i])) i++;
            while (j<b.Length && char.IsAsciiDigit(b[j])) j++;
            if (i!=j) return i.CompareTo(j);
            int numeric = a[..i].SequenceCompareTo(b[..j]);
            if (numeric!=0) return Math.Sign(numeric);
            a=a[i..]; b=b[j..];
        }
        return 0;
    }
}
