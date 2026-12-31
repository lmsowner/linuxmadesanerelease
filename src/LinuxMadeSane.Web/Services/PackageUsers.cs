// Copyright (c) 2026 LMS Developer. See LICENSE.
namespace LinuxMadeSane.Web.Services;

internal sealed record PackageUsers(DateTimeOffset CheckedAt, string[] Groups)
{
    public static PackageUsers Describe(DateTimeOffset at, string[]? programs)
    {
        if (programs == null) return new(at, ["LMS couldn’t check which programs are using this package."]);
        var labels = programs.Select(value => value.Split(':', 2)).Where(parts => parts.Length == 2)
            .GroupBy(parts => parts[0]).Select(group =>
            {
                var category = group.Key switch
                {
                    "system" => "System services",
                    "user" => "Apps and background programs",
                    _ => "Other programs"
                };
                return category + " · " + string.Join(", ", group.Select(parts => parts[1]).Distinct());
            }).ToArray();
        if (labels.Length == 0) return new(at, ["LMS couldn’t identify any running programs using this package. Some apps only use it when needed."]);
        return new(at, programs.Length >= 12 ? [..labels, "Showing up to 12 programs."] : labels);
    }

}
