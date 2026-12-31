// Copyright (c) 2026 LMS Developer. All rights reserved.
// Applicable licence and release scope: see LICENSE.md for details.

namespace LinuxMadeSane.Web.Services;

internal static class FileBrowserPath
{
    // Linux treats whitespace as part of a name. Only literal "." and ".."
    // are special. Selection, navigation and cached results must agree.
    internal static string Normalize(string path)
    {
        if (string.IsNullOrEmpty(path))
        {
            return "/";
        }

        if (path is "/" or ".")
        {
            return path;
        }

        // Common local and SFTP entries are already canonical. Preserve names
        // containing whitespace and dot-prefixed files exactly.
        if (path != ".." && !path.EndsWith('/') && !path.StartsWith("./", StringComparison.Ordinal) &&
            !path.StartsWith("../", StringComparison.Ordinal) && !path.Contains("//", StringComparison.Ordinal) &&
            !path.Contains("/.", StringComparison.Ordinal))
            return path;

        var hasLeadingSlash = path.StartsWith("/", StringComparison.Ordinal);
        var parts = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var normalizedParts = new List<string>();
        foreach (var part in parts)
        {
            if (part == ".")
            {
                continue;
            }

            if (part == "..")
            {
                if (normalizedParts.Count > 0 && normalizedParts[^1] != "..")
                {
                    normalizedParts.RemoveAt(normalizedParts.Count - 1);
                }
                else if (!hasLeadingSlash)
                {
                    normalizedParts.Add(part);
                }

                continue;
            }

            normalizedParts.Add(part);
        }

        if (normalizedParts.Count == 0)
        {
            return hasLeadingSlash ? "/" : ".";
        }

        return hasLeadingSlash
            ? "/" + string.Join("/", normalizedParts)
            : string.Join("/", normalizedParts);
    }
}
