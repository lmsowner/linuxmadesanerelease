// Copyright (c) 2026 LMS Developer. All rights reserved.
// Applicable licence and release scope: see LICENSE.md for details.
using System.Security.Claims;
namespace LinuxMadeSane.Web.Services.Licensing;
public sealed class LicensingAccess(IConfiguration config)
{
    // As in the licensing component, preserve validated recovery and remote grants.
    // Ordinary direct sign-in requires the configured user allowlist.
    public bool CanAdminister(ClaimsPrincipal user, bool trustedLocal) => trustedLocal || Listed(user, "Licensing:AdministratorUserIds");
    public bool CanBill(ClaimsPrincipal user, bool trustedLocal) => CanAdminister(user, trustedLocal) || Listed(user, "Licensing:BillingUserIds");
    public static bool Trusted(HttpContext context) =>
        !ManagementAccess.Delegated(context) && context.User.Identity?.IsAuthenticated != true && ManagementAccess.ExplicitSession(context);
    public static string Actor(ClaimsPrincipal user, bool trustedLocal) => trustedLocal ? "trusted-local-administrator" :
        user.FindFirstValue(ClaimTypes.NameIdentifier) ?? throw new UnauthorizedAccessException();
    private bool Listed(ClaimsPrincipal user, string key) => user.Identity?.IsAuthenticated == true &&
        Guid.TryParse(user.FindFirstValue(ClaimTypes.NameIdentifier), out var id) && id != Guid.Empty &&
        config.GetSection(key).Get<string[]>()?.Any(v => Guid.TryParse(v, out var allowed) && allowed == id) == true;
}
