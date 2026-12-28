// Copyright (c) 2026 LMS Developer. All rights reserved.
// Applicable licence and release scope: see LICENSE.md for details.

using System.Text.Encodings.Web;
using LinuxMadeSane.Core.Models;

namespace LinuxMadeSane.Infrastructure.Services.Notifications;

public sealed record NotificationEmail(string Subject, string Html)
{
    public static NotificationEmail Compose(LoginBrand brand, string host, string title,
        IEnumerable<ActivityRow> activities, DateTimeOffset now)
    {
        static string H(string value) => HtmlEncoder.Default.Encode(value);
        var rows = activities.OrderBy(r => r.Kind switch
        {
            Activity.Critical => 0, Activity.Failure => 1, Activity.Storage => 2, Activity.High => 3,
            _ when NotificationCatalog.Rules[r.Kind].Recommended == MailRule.Alert => 2,
            _ => 4
        }).ThenByDescending(r => r.LastUtc).ToArray();
        var top = rows.First();
        var count = rows.Sum(r => (long)r.Count);
        var headline = top.Kind switch
        {
            Activity.Critical => top.Count == 1 ? "1 priority CVE" : $"{top.Count} priority CVEs",
            Activity.Failure => top.Count == 1 ? "1 service failure" : $"{top.Count} service failures",
            Activity.High => top.Count == 1 ? "1 high severity CVE" : $"{top.Count} high severity CVEs",
            _ when NotificationCatalog.Rules[top.Kind].Recommended == MailRule.Alert || rows.Length == 1 =>
                top.Count > 1 ? $"{top.Name} × {top.Count}" : top.Name,
            _ => $"{count} server events"
        };
        var accent = brand.Accent is { Length: 7 } && brand.Accent[0] == '#' && brand.Accent.Skip(1).All(char.IsAsciiHexDigit)
            ? brand.Accent : LoginBrand.Classic.Accent;
        var dark = brand.Style is "night" or "terminal";
        var paper = dark ? "#132238" : "#ffffff";
        var ink = dark ? "#f1f5fc" : "#13243a";
        var muted = dark ? "#b7c8df" : "#526175";
        var line = dark ? "#334966" : "#dee5ed";
        var alert = NotificationCatalog.Rules[top.Kind].Recommended == MailRule.Alert;
        var emphasis = alert ? (dark ? "#ffb3ab" : "#a02e24") : muted;
        var font = brand.Style == "terminal" ? "Courier New,monospace" : "Arial,Helvetica,sans-serif";
        const int maxRows = 40;
        var overflow = rows.Length > maxRows ? $"<tr><td style='padding:12px 0;color:{muted}'>View {rows.Length - maxRows} more categories in Server activity.</td></tr>" : "";
        var sections = rows.Take(maxRows).Select(row => $"""
            <tr><td style="border-top:1px solid {line};padding:14px 0;overflow-wrap:anywhere;word-break:break-word">
            <div style="font-size:15px;line-height:26px;color:{ink};font-weight:bold"><span style="display:inline-block;min-width:16px;padding:0 6px;text-align:center;background:{(dark ? "#2b425e" : "#edf1f7")};border-radius:6px;margin-right:8px">{row.Count}</span>{H(row.Name)}</div>
            {(row.Examples.Length == 0 ? "" : $"<div style='color:{muted};font-size:14px;line-height:21px;margin-top:4px'>{H(row.Examples)}</div>")}
            <div style="color:{muted};font-size:12px;line-height:18px;margin-top:4px">Last seen {row.LastUtc.UtcDateTime:dd MMM HH:mm} UTC</div>
            </td></tr>
            """);
        var action = top.Kind switch
        {
            Activity.Critical or Activity.High => "Review affected packages and available fixes in Updates → Package Updates → Vulnerabilities.",
            Activity.Failure => "Check the service status and recent errors in System before restarting anything.",
            Activity.Storage => "Check available space on / in Overview → Drive Usage.",
            Activity.BackupFailed or Activity.RestoreFailed or Activity.RepositoryFailure => "Review History & logs in Backup & Storage.",
            Activity.DefenceIncident => "Review the latest incidents in Active Defence.",
            Activity.PackagesFailed or Activity.RepairFailed => "Check the host update log in Package Updates.",
            Activity.ContainerOom or Activity.ContainerUnhealthy or Activity.ContainerFailed => "Review container status and logs in Docker entries.",
            _ => ""
        };
        var html = $"""
            <div style="background:{(dark ? "#091424" : "#eff3f8")};padding:20px 8px;font-family:{font};color:{ink}">
            <table role="presentation" width="100%" align="center" cellspacing="0" cellpadding="0" style="margin:auto;max-width:600px;background:{paper};border-top:6px solid {accent};border-radius:10px;table-layout:fixed">
            <tr><td style="padding:22px 24px 8px;overflow-wrap:anywhere">
            <div style="font-size:14px;color:{muted};font-weight:bold">{H(brand.Name)} &nbsp; / &nbsp; {H(host)}</div>
            <div style="margin:22px 0 6px;font-size:12px;letter-spacing:1.2px;text-transform:uppercase;font-weight:bold;color:{emphasis}">{H(title)}</div>
            <div style="font-size:28px;line-height:34px;font-weight:bold;color:{ink}">{H(headline)}</div>
            {(action.Length == 0 ? "" : $"<div style='font-size:15px;line-height:22px;margin:12px 0;color:{ink}'>{H(action)}</div>")}
            </td></tr>
            <tr><td style="padding:8px 24px"><table role="presentation" width="100%" cellspacing="0" cellpadding="0" style="table-layout:fixed">
            {string.Concat(sections)}{overflow}</table></td></tr>
            <tr><td style="padding:14px 24px;border-top:1px solid {line};font-size:12px;color:{muted}">{now.UtcDateTime:dd MMM yyyy HH:mm} UTC &nbsp; &middot; &nbsp; Networking &rarr; Messaging &rarr; Notifications</td></tr>
            </table></div>
            """;
        return new($"{host} · {headline} · {title}", html);
    }
}
