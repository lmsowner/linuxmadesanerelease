// Copyright (c) 2026 LMS Developer. All rights reserved.
// Applicable licence and release scope: see LICENSE.md for details.

// Copyright (c) 2026 LMS Developer. All rights reserved.
using System.Net.Mail;
using System.Security.Claims;
using LinuxMadeSane.AccountEnrollment;
using LinuxMadeSane.Core.Models;
using LinuxMadeSane.Infrastructure.Persistence;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using System.Security.Cryptography;
using LinuxMadeSane.Application.Contracts.EdgeGateway;
using LinuxMadeSane.Application.Interfaces;
using LinuxMadeSane.Core.Abstractions;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.WebUtilities;

namespace LinuxMadeSane.Web.Services;

internal sealed record AccountCopyShare(Guid Registration, string Generation, string Issuer, string Origin, Guid Subject, string Host, string Destination, Guid CreatedUser = default);

internal sealed record RegisteredAccountRequest(string Issuer, DirectAssertion Assertion, string Browser);

internal sealed record RegisteredAccountEnrollment(Guid Administrator, Guid Operation, EnrollmentReply Challenge);

internal static class RegisteredAccountPairing
{
    internal static string Path(Guid id) => $"/hosts/pair-account/{id:D}";
    private static string Cookie(Guid id) => $"__Host-lms-account-pair-{id:N}";

    internal static IResult Begin(HttpContext context, string issuer, DirectAssertion assertion)
    {
        var id = Guid.NewGuid();
        var browser = WebEncoders.Base64UrlEncode(RandomNumberGenerator.GetBytes(32));
        context.RequestServices.GetRequiredService<BrowserRegistrationState>().Put(id.ToString(), new RegisteredAccountRequest(issuer, assertion, browser));
        context.Response.Cookies.Append(Cookie(id), browser, new CookieOptions
        {
            HttpOnly = true, Secure = true, SameSite = SameSiteMode.Lax, Path = "/", MaxAge = TimeSpan.FromMinutes(10)
        });
        return Results.LocalRedirect(Path(id));
    }

    internal static RegisteredAccountRequest? Read(HttpContext context, Guid id)
    {
        var services = context.RequestServices;
        var request = services.GetRequiredService<BrowserRegistrationState>().Get<RegisteredAccountRequest>(id.ToString());
        return request != null && request.Browser == context.Request.Cookies[Cookie(id)] && context.Request.IsHttps &&
            services.GetRequiredService<IConfiguration>().GetValue("DirectConnect:Enabled", true) &&
            !services.GetRequiredService<IConfiguration>().GetSection($"DirectConnect:TrustedIssuers:{request.Issuer}").Exists() &&
            request.Assertion.Host == (LanBrowserConnect.DirectListener(context) ? context.Request.Host.Value : context.Request.Host.Host) &&
            request.Assertion.RegistrationId is Guid registration &&
            services.GetRequiredService<LmsManagementStore>().MatchesIncoming(registration, request.Assertion.RegistrationGeneration, request.Issuer, request.Assertion.Host)
            ? request : null;
    }

    internal static Guid? Approver(ClaimsPrincipal user) =>
        long.TryParse(user.FindFirstValue("auth_time"), out var time) && DirectLmsConnect.Fresh(time)
            ? LmsAccountPairings.Account(user) : null;

    internal static bool IsAccountEmail(string? name) =>
        name is { Length: > 0 and <= 254 } && MailAddress.TryCreate(name, out var email) && email.Address == name;

    internal static RegisteredAccountEnrollment? Enrollment(BrowserRegistrationState state, Guid id, Guid? administrator) =>
        state.Get<RegisteredAccountEnrollment>(id.ToString()) is { } pending && pending.Administrator == administrator ? pending : null;

    private static async Task<IResult> EnrollAsync(Guid id, HttpContext context, RegisteredAccountRequest request, Guid administrator,
        string action, string code, BrowserRegistrationState state, DirectLmsConnect connect, LmsAccountPairings links,
        IEdgeGatewayService gateway, EdgeGatewayOptions options, ILogger<DirectLmsConnect> log)
    {
        var token = context.RequestAborted;
        var a = request.Assertion;
        var email = a.AccountName;
        if (!IsAccountEmail(email)) return Results.BadRequest();
        if (links.Mapped(request.Issuer, a.Origin, a.Subject) != null ||
            links.MappedRegistration(a.RegistrationId!.Value, a.RegistrationGeneration!, request.Issuer, a.Origin, a.Subject) != null)
            return Results.LocalRedirect(Path(id) + "?denied=1");
        var pending = Enrollment(state, id, administrator);
        if (action == "create" && pending != null) return Results.LocalRedirect(Path(id));
        if (action == "verify" && pending == null) return Results.LocalRedirect(Path(id) + "?setup=expired");
        var operation = pending?.Operation ?? Guid.NewGuid();
        var enrollment = new EnrollmentRequest(operation, email!, SecuritySessionPolicy.DefaultSessionLifetimeMinutes,
            pending?.Challenge.Ticket, action == "verify" ? code : null);
        var services = context.RequestServices;
        var db = services.GetRequiredService<LinuxMadeSaneDbContext>();
        await db.Database.OpenConnectionAsync(token);
        EnrollmentReply reply;
        try
        {
            reply = await AccountEnrollmentWorker.ExecuteAsync(enrollment, db.Database.GetDbConnection(),
                services.GetRequiredService<IDataProtectionProvider>());
        }
        finally { await db.Database.CloseConnectionAsync(); }

        if (reply.Status == "pending")
        {
            state.Put(id.ToString(), new RegisteredAccountEnrollment(administrator, operation, reply));
            return Results.LocalRedirect(Path(id));
        }
        if (reply.Status == "invalid") return Results.LocalRedirect(Path(id) + "?setup=code");
        state.Remove<RegisteredAccountEnrollment>(id.ToString());
        if (reply.Status == "expired") return Results.LocalRedirect(Path(id) + "?setup=expired");
        if (reply.Status != "verified" || reply.CreatedUser != operation)
            return Results.LocalRedirect(Path(id) + "?setup=existing");

        // Recheck live authority after the OTP transaction. A verified account can also sign in locally.
        if (Read(context, id) == null || Approver(context.User) != administrator ||
            await connect.FindHandoffAccountAsync(operation, a.Host, gateway, options, token) is not { } created)
            return Results.LocalRedirect(Path(id) + "?setup=unlinked");
        try { links.LinkRegistration(a.RegistrationId.Value, a.RegistrationGeneration!, request.Issuer, a.Origin, a.Subject, operation); }
        catch (InvalidOperationException) { return Results.LocalRedirect(Path(id) + "?setup=unlinked"); }
        Finish(context, id, state);
        log.LogInformation("LMS administrator {Administrator} created and shared account {User} with registration {Registration} and source account {Subject}", administrator, operation, a.RegistrationId, a.Subject);
        await Program.SignInLmsUserAsync(context, created, "otp");
        return Results.LocalRedirect(a.Path);
    }

    private static void Finish(HttpContext context, Guid id, BrowserRegistrationState state)
    {
        state.Remove<RegisteredAccountEnrollment>(id.ToString());
        state.Remove<RegisteredAccountRequest>(id.ToString());
        context.Response.Cookies.Delete(Cookie(id), new CookieOptions { Secure = true, Path = "/" });
    }

    // Exposed exclusively on the service's private Unix socket to the destination enrollment worker.
    internal static async Task<IResult> ShareCreatedAsync(IServiceScopeFactory scopes, HttpContext context)
    {
        if (context.Connection.LocalIpAddress != null || context.Request.ContentLength is null or <= 0 or > 4096) return Results.BadRequest();
        var share = await context.Request.ReadFromJsonAsync<AccountCopyShare>(context.RequestAborted);
        if (share == null || share.Subject == Guid.Empty || share.CreatedUser == Guid.Empty ||
            !Uri.TryCreate(share.Origin, UriKind.Absolute, out var origin) || origin.Scheme != "https" ||
            origin.UserInfo.Length != 0 || origin.GetLeftPart(UriPartial.Authority) != share.Origin) return Results.BadRequest();
        using var scope = scopes.CreateScope();
        var services = scope.ServiceProvider;
        var config = services.GetRequiredService<IConfiguration>();
        var peers = services.GetRequiredService<LmsManagementStore>();
        if (!config.GetValue("DirectConnect:Enabled", true) || config.GetSection($"DirectConnect:TrustedIssuers:{share.Issuer}").Exists() ||
            !peers.MatchesIncoming(share.Registration, share.Generation, share.Issuer, share.Host) ||
            peers.Get(true, share.Registration)?.Registration.Fingerprint != share.Destination ||
            await services.GetRequiredService<ISecurityUserStore>().GetAsync(share.CreatedUser, context.RequestAborted) is not { IsEnabled: true })
            return Results.Conflict();
        try { services.GetRequiredService<LmsAccountPairings>().LinkRegistration(share.Registration, share.Generation, share.Issuer, share.Origin, share.Subject, share.CreatedUser); }
        catch (InvalidOperationException) { return Results.Conflict(); }
        services.GetRequiredService<ILogger<DirectLmsConnect>>().LogInformation("New LMS account {User} shared with registration {Registration} and source account {Subject}", share.CreatedUser, share.Registration, share.Subject);
        return Results.NoContent();
    }

    internal static void Map(WebApplication app) =>
        app.MapPost("/hosts/pair-account/{id:guid}/approve", ApproveAsync).RequireRateLimiting("lms-auth-verify");

    internal static async Task<IResult> ApproveAsync(Guid id, HttpContext context, IAntiforgery csrf, BrowserRegistrationState state,
        DirectLmsConnect connect, LmsAccountPairings links, IEdgeGatewayService gateway, EdgeGatewayOptions options, ILogger<DirectLmsConnect> log)
    {
        context.Response.Headers.CacheControl = "no-store";
        if (context.Request.ContentLength is > 16384) return Results.BadRequest();
        if (!context.Request.IsHttps || context.Request.Headers.Origin.ToString() != $"https://{context.Request.Host}") return Results.StatusCode(StatusCodes.Status403Forbidden);
        try { await csrf.ValidateRequestAsync(context); }
        catch (AntiforgeryValidationException) { return Results.BadRequest(); }
        await state.ApprovalGate.WaitAsync(context.RequestAborted);
        try
        {
            var request = Read(context, id);
            if (request == null || Approver(context.User) is not Guid user) return Results.LocalRedirect(Path(id));
            var a = request.Assertion;
            if (await connect.FindHandoffAccountAsync(user, a.Host, gateway, options, context.RequestAborted) == null)
                return Results.LocalRedirect(Path(id) + "?denied=1");
            var form = context.Request.HasFormContentType ? await context.Request.ReadFormAsync(context.RequestAborted) : null;
            var action = form?["operation"].ToString();
            if (action is "create" or "verify")
                return await EnrollAsync(id, context, request, user, action, string.Concat(form!["code"].ToArray()), state, connect, links, gateway, options, log);
            if (!string.IsNullOrEmpty(action)) return Results.BadRequest();
            try { links.LinkRegistration(a.RegistrationId!.Value, a.RegistrationGeneration!, request.Issuer, a.Origin, a.Subject, user); }
            catch (InvalidOperationException) { return Results.LocalRedirect(Path(id) + "?denied=1"); }
            Finish(context, id, state);
            log.LogInformation("LMS account {User} approved account sharing for registration {Registration} and source account {Subject}", user, a.RegistrationId, a.Subject);
            return Results.LocalRedirect(a.Path);
        }
        finally { state.ApprovalGate.Release(); }
    }
}
