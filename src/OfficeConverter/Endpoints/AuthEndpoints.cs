using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Negotiate;
using OfficeConverter.Services;
using static OfficeConverter.AuthConstants;

namespace OfficeConverter;

public static class AuthEndpoints
{
    internal static void MapAuthEndpoints(this WebApplication app)
    {
        app.MapGet("/api/me", (
            HttpContext context,
            AuthorizationGroupService authorizationGroups,
            AdminSessionVersionService adminSessions) =>
        {
            var currentAdminSession = adminSessions.IsCurrent(context.User);
            return Results.Ok(new
            {
                name = context.User.Identity?.Name,
                authenticationType = context.User.Identity?.AuthenticationType,
                isAdministrator = authorizationGroups.AdministratorGroups.Any(context.User.IsInRole)
                    || (currentAdminSession
                        && context.User.HasClaim(LocalAdminService.BreakGlassClaimType, "true")),
                isBreakGlassAdmin = currentAdminSession
                    && context.User.HasClaim(LocalAdminService.BreakGlassClaimType, "true"),
            });
        });

        app.MapPost("/api/local-admin/login", async (
            LocalAdminLoginRequest request,
            HttpContext context,
            LocalAdminService localAdmin,
            AdminSessionVersionService adminSessions,
            AuditLogService audit,
            CancellationToken cancellationToken) =>
        {
            if (!EndpointHelpers.IsSafeAdminMutation(context.Request))
                return Results.BadRequest("Sign-in requires HTTPS or a loopback connection and a same-origin request.");

            var username = request.Username ?? string.Empty;
            var password = request.Password ?? string.Empty;
            var versionBeforeAuthentication = adminSessions.Capture();
            var verified = await localAdmin.VerifyPasswordAsync(username, password, cancellationToken);
            if (!verified)
            {
                await audit.WriteAsync(context, "local-admin-login", "failure",
                    new Dictionary<string, object?> { ["username"] = EndpointHelpers.SanitizeForAudit(username) }, CancellationToken.None);
                return Results.Unauthorized();
            }
            if (!adminSessions.TryIssue(versionBeforeAuthentication, out var issuedVersion))
                return Results.Conflict("Administrator security settings changed during sign-in. Try again.");

            var identity = new System.Security.Claims.ClaimsIdentity(LocalAdminAuthenticationScheme);
            identity.AddClaim(new System.Security.Claims.Claim(System.Security.Claims.ClaimTypes.Name, localAdmin.Username));
            identity.AddClaim(new System.Security.Claims.Claim(LocalAdminService.BreakGlassClaimType, "true"));
            identity.AddClaim(new System.Security.Claims.Claim(
                AdminSessionVersionService.ClaimType,
                issuedVersion));
            context.Response.Cookies.Delete(SignedOutCookieName);
            await context.SignInAsync(LocalAdminAuthenticationScheme, new System.Security.Claims.ClaimsPrincipal(identity));

            await audit.WriteAsync(context, "local-admin-login", "success", cancellationToken: cancellationToken);
            return Results.Ok(new { username = localAdmin.Username });
        }).AllowAnonymous().RequireRateLimiting("local-admin-login");

        app.MapPost("/api/logout", async (HttpContext context, AuditLogService audit) =>
        {
            if (!EndpointHelpers.IsSafeAdminMutation(context.Request))
                return Results.BadRequest("Sign-out requires HTTPS or a loopback connection and a same-origin request.");

            await context.SignOutAsync(LocalAdminAuthenticationScheme);
            context.Response.Cookies.Append(
                SignedOutCookieName,
                "1",
                new CookieOptions
                {
                    Path = "/",
                    HttpOnly = true,
                    SameSite = SameSiteMode.Strict,
                    Secure = true,
                    MaxAge = TimeSpan.FromHours(8),
                    IsEssential = true,
                });
            await audit.WriteAsync(context, "admin-logout", "success", cancellationToken: CancellationToken.None);
            return Results.Ok();
        }).RequireAuthorization("Administrators");

        app.MapPost("/api/windows-login", async (
            HttpContext context,
            AuthorizationGroupService authorization,
            AdminSessionVersionService adminSessions,
            AuditLogService audit) =>
        {
            if (!EndpointHelpers.IsSafeAdminMutation(context.Request))
                return Results.BadRequest("Windows sign-in requires HTTPS or a loopback connection and a same-origin request.");

            // Always authenticate the Negotiate scheme explicitly. context.User may contain
            // an expired-version local-admin cookie, which must not suppress Windows sign-in.
            var versionBeforeAuthentication = adminSessions.Capture();
            var windowsPrincipal =
                (await context.AuthenticateAsync(NegotiateDefaults.AuthenticationScheme)).Principal;
            if (windowsPrincipal?.Identity?.IsAuthenticated != true)
                return Results.Challenge(
                    authenticationSchemes: [NegotiateDefaults.AuthenticationScheme]);
            if (!authorization.AdministratorGroups.Any(windowsPrincipal.IsInRole))
            {
                await audit.WriteAsync(context, "windows-admin-login", "forbidden",
                    cancellationToken: CancellationToken.None);
                return Results.Forbid();
            }
            if (!adminSessions.TryIssue(versionBeforeAuthentication, out var issuedVersion))
                return Results.Conflict("Administrator security settings changed during sign-in. Try again.");

            var identity = new System.Security.Claims.ClaimsIdentity(LocalAdminAuthenticationScheme);
            identity.AddClaim(new System.Security.Claims.Claim(System.Security.Claims.ClaimTypes.Name, windowsPrincipal.Identity.Name ?? "Windows administrator"));
            identity.AddClaim(new System.Security.Claims.Claim("urn:officeconverter:administrator-session", "true"));
            identity.AddClaim(new System.Security.Claims.Claim(
                AdminSessionVersionService.ClaimType,
                issuedVersion));
            await context.SignInAsync(LocalAdminAuthenticationScheme, new System.Security.Claims.ClaimsPrincipal(identity));
            context.Response.Cookies.Delete(SignedOutCookieName);
            await audit.WriteAsync(context, "windows-admin-login", "success",
                cancellationToken: CancellationToken.None);
            return Results.Ok();
        }).AllowAnonymous();
    }
}
