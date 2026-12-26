// Copyright (c) 2026 LMS Developer. All rights reserved.
// Applicable licence and release scope: see LICENSE.md for details.

// Copyright (c) 2026 LMS Developer. All rights reserved.
using System.Net;
using System.Text.RegularExpressions;

namespace LinuxMadeSane.Core.Abstractions;

public interface INetworkAddressLists
{
    Task<string[]> NamesAsync(CancellationToken ct);
    Task<bool?> ContainsAsync(string name, IPAddress peer, CancellationToken ct);
}

public static class NetworkAliasName
{
    public static bool Valid(string? value) => value is { Length: > 0 and <= 24 } &&
        Regex.IsMatch(value, "^[a-z][a-z0-9_-]*\\z", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
    public static bool Reference(string value) => (value.StartsWith('@') && Valid(value[1..])) ||
        (value.StartsWith("!@", StringComparison.Ordinal) && Valid(value[2..]));
}
