// Copyright (c) 2026 LMS Developer. See LICENSE.
using System.Text.RegularExpressions;

namespace LinuxMadeSane.Web.Services;

// Presentation only. Never use these phrases to infer exposure, suppress an advisory,
// change severity or decide whether a package is fixed.
internal static partial class IssueImpact
{
    internal const string Unknown = "We can’t tell from the report what could happen.";
    internal const string Stop = "An affected app or service could stop working.";
    internal const string Read = "Someone could see information they shouldn’t have access to.";
    internal const string Change = "Someone could change or delete data without permission.";
    internal const string Run = "Someone could run their own instructions on the affected system.";
    internal const string Permissions = "Someone could gain permissions they shouldn’t have.";
    internal const string SignIn = "Someone could get in without signing in.";

    [GeneratedRegex(@"\b(?:no|not|never|cannot|can't|doesn't|isn't|won't|without evidence|unlikely|unconfirmed|disputed|ruled out|unrelated|prevent(?:s|ed|ing)?)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex Uncertain();

    // Match stated effects, not causes such as memory errors, library names or CVE numbers.
    internal static string Describe(string? description)
    {
        if (string.IsNullOrWhiteSpace(description)) return Unknown;
        var text = string.Join(' ', description.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
            .Replace('-', ' ').Replace('’', '\'').ToLowerInvariant();
        if (Uncertain().IsMatch(text)) return Unknown;
        bool Has(params string[] terms) => terms.Any(term => text.Contains(term, StringComparison.Ordinal));
        var effects = new List<string>(2);
        if (Has("arbitrary code execution","remote code execution","execute arbitrary code","execute arbitrary commands","run arbitrary code")) effects.Add(Run);
        if (Has("privilege escalation","escalation of privilege","gain elevated privileges","gain higher privileges","elevate privileges")) effects.Add(Permissions);
        if (Has("bypass authentication","authentication bypass","bypass login")) effects.Add(SignIn);
        if (Has("disclosure of sensitive information","information disclosure","expose sensitive data","read sensitive information","read arbitrary files","leak sensitive information")) effects.Add(Read);
        if (Has("overwrite arbitrary files","delete arbitrary files","modify arbitrary files","unauthorized modification of data")) effects.Add(Change);
        if (Has("denial of service","crash the app","crash an app","crash the service","crash the server","cause a crash","application crash","service crash","kernel panic","stop responding")) effects.Add(Stop);
        return effects.Count == 0 ? Unknown : string.Join(" ", effects);
    }
}
