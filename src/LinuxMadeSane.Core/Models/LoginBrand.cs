// Copyright (c) 2026 LMS Developer. All rights reserved.
// Applicable licence and release scope: see LICENSE.md for details.
using System.Buffers.Binary;
using System.Text.Json.Serialization;

namespace LinuxMadeSane.Core.Models;

public sealed record LoginStyle(string Id, string Label, string Accent)
{
    public string Audience => Id switch
    {
        "academy" or "club" or "prism" or "orbit" => "Education",
        "classic" or "lab" or "stack" or "terminal" or "summit" or "tide" => "Home lab",
        _ => "Professional"
    };
}

public sealed record LoginBrand(string Style, string Name, string Welcome, string Accent, string? Logo)
{
    public const int MaxLogoBytes = 96 * 1024;
    public static readonly IReadOnlyList<LoginStyle> Styles = [
        new("classic", "LMS Classic", "#007AFF"),
        new("slate", "Slate", "#465E74"),
        new("blueprint", "Blueprint", "#235AD9"),
        new("summit", "Summit", "#097A73"),
        new("orbit", "Orbit", "#6453C6"),
        new("paper", "Paper", "#945C22"),
        new("terminal", "Terminal", "#09794E"),
        new("tide", "Tide", "#036D94"),
        new("prism", "Prism", "#B23A67"),
        new("metro", "Metro", "#AC491B"),
        new("minimal", "Minimal", "#315C9A"),
        new("academy", "Tux Academy", "#2357AD"),
        new("club", "Code Club", "#604CC0"),
        new("lab", "Tux Lab", "#227280"),
        new("stack", "Home Stack", "#146354"),
        new("monogram", "Monogram", "#324862"),
        new("night", "Night Shift", "#3257AC")
    ];

    public static LoginBrand Classic { get; } = Preset("classic");
    public static LoginBrand Preset(string id)
    {
        var style = Styles.FirstOrDefault(s => s.Id == id) ?? throw new ArgumentException("Choose a login design.");
        return new(style.Id, "Linux Made Sane", "Server management", style.Accent, null);
    }

    [JsonIgnore] public bool ShowsTux => Style is "academy" or "club" or "lab";
    [JsonIgnore] public bool ShowsInitials => Style is "stack" or "monogram" or "night";
    [JsonIgnore] public string? LogoUrl => Logo is null ? null : "data:image/png;base64," + Logo;

    // The same allow-list runs on the Portal and on the receiving server. Never
    // accept markup, URLs, arbitrary CSS, scripts or a replacement sign-in form.
    public LoginBrand ValidateCustom()
    {
        if (Style == "classic" || !Styles.Any(s => s.Id == Style))
            throw new ArgumentException("Choose a design for your organisation.");
        if (string.IsNullOrWhiteSpace(Name) || Name.Length > 48 || Name.Any(char.IsControl))
            throw new ArgumentException("Enter a display name of up to 48 characters.");
        if (Welcome is null || Welcome.Length > 100 || Welcome.Any(char.IsControl))
            throw new ArgumentException("Use one line of up to 100 characters for the welcome message.");
        if (Accent is not { Length: 7 } || Accent[0] != '#' || !Accent.Skip(1).All(char.IsAsciiHexDigit))
            throw new ArgumentException("Use six hexadecimal digits for your colour, such as #165A76.");
        if (Logo is not null)
        {
            if (Logo.Length > MaxLogoBytes * 4 / 3) throw new ArgumentException("Choose a PNG up to 96 KB.");
            byte[] bytes;
            try { bytes = Convert.FromBase64String(Logo); }
            catch (FormatException) { throw new ArgumentException("Choose a PNG logo."); }
            if (bytes.Length < 57 || !bytes.AsSpan(0, 8).SequenceEqual(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }) ||
                !bytes.AsSpan(12, 4).SequenceEqual("IHDR"u8) ||
                BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(16)) is 0 or > 1024 ||
                BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(20)) is 0 or > 1024 ||
                !bytes.AsSpan(bytes.Length - 8, 4).SequenceEqual("IEND"u8))
                throw new ArgumentException("Use a PNG logo no larger than 1024 × 1024 pixels.");
        }
        return this with { Name = Name.Trim(), Welcome = Welcome.Trim() };
    }
}

public sealed record PortalLoginBrand(Guid OrganisationId, Guid InstanceId, DateTimeOffset ExpiresUtc, LoginBrand Brand);
