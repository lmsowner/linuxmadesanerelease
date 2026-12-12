// Copyright (c) 2026 LMS Developer. All rights reserved.
// Applicable licence and release scope: see LICENSE.md for details.

using System.Text.Json;
using System.Text.RegularExpressions;
using Markdig;
using Markdig.Syntax;
using Markdig.Syntax.Inlines;

namespace LinuxMadeSane.Web.Services;

public static class AboutCredits
{
    public const string WebsiteUrl = "https://www.linuxmadesane.com";
    public const string PurchaseUrl = WebsiteUrl + "/contact?topic=licensing";
    public const string SupportAgreementUrl = WebsiteUrl + "/contact?topic=support";
    public const string GitHubUrl = "https://github.com/lmsowner/linuxmadesanerelease";

    public static IReadOnlyList<AboutPackage> Packages { get; } =
        JsonSerializer.Deserialize<AboutPackage[]>(ReadResource("about-packages.json"))!
            .Concat(JsonSerializer.Deserialize<AboutPackage[]>(ReadResource("about-browser-packages.json"))!)
            .OrderBy(package => package.Name, StringComparer.OrdinalIgnoreCase)
            .ToArray();

    public static IReadOnlyList<AboutNotice> Notices { get; } = new[]
    {
        new AboutNotice("LMS licence", "LICENSE"),
        new AboutNotice("Usage policy", "LICENSING.md"),
        new AboutNotice("Commercial terms", "COMMERCIAL-LICENSE.md"),
        new AboutNotice("Copyright", "NOTICE"),
        new AboutNotice("Third-party notices", "THIRD-PARTY-NOTICES.md"),
        new AboutNotice("Trademarks", "TRADEMARKS.md")
    };

    private static string ReadResource(string name)
    {
        using var stream = typeof(AboutCredits).Assembly.GetManifestResourceStream($"Lms.About.{name}")
            ?? throw new InvalidOperationException($"Missing About resource: {name}");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    private static readonly MarkdownPipeline DocumentPipeline = new MarkdownPipelineBuilder().DisableHtml().UsePipeTables().Build();

    // Render only the legal documents embedded with this build. Apply heading structure to the
    // two plain-text notices while retaining the distributed text for acceptance and downloads.
    private static string FormatDocument(AboutNotice notice)
    {
        var source = notice.Text.ReplaceLineEndings("\n");
        if (notice.FileName is "NOTICE" or "LICENSE")
        {
            source = "# " + source;
            if (notice.FileName == "LICENSE")
                source = Regex.Replace(source, @"^(\d+\. [A-Z][A-Z0-9 ,’'–-]+)$", "## $1", RegexOptions.Multiline);
        }

        var document = Markdown.Parse(source, DocumentPipeline);
        foreach (var heading in document.Descendants<HeadingBlock>())
            heading.Level = Math.Min(heading.Level + 1, 6);
        foreach (var link in document.Descendants<LinkInline>().ToArray())
        {
            if (Uri.TryCreate(link.Url, UriKind.Absolute, out var url) && url.Scheme == Uri.UriSchemeHttps) continue;
            if (Notices.Any(n => n.FileName == link.Url && n.FileName != "THIRD-PARTY-NOTICES.md"))
                link.Url = "/about?tab=licensing&document=" + Uri.EscapeDataString(link.Url!);
            else if (link.Url == "docs/licensing-faq.md")
                link.Url = GitHubUrl + "/blob/main/" + link.Url;
            else
            {
                // Internal repository references are useful as filenames even when absent from the public release.
                link.InsertAfter(new LiteralInline(" (" + link.Url + ")"));
                link.ReplaceBy(new ContainerInline(), copyChildren: true);
            }
        }
        return document.ToHtml(DocumentPipeline);
    }

    public sealed record AboutNotice(string Title, string FileName)
    {
        public string Text { get; } = ReadResource(FileName);
        private string? html;
        public string Html => html ??= FormatDocument(this);
    }
}

public sealed record AboutPackage(
    string Name, string Version, string[] Groups, string License, string LicenseUrl,
    string Url, string PackageUrl, string Authors, string Description);
