using OfficeConverter.Services;

namespace OfficeConverter;

public static class AdminEndpoints
{
    internal static void MapAdminEndpoints(this WebApplication app)
    {
        app.MapGet("/api/admin/status", async (
            HttpContext context,
            LibreOfficeConversionService converter,
            LocalAdminService localAdmin,
            AuthorizationGroupService groups,
            CancellationToken cancellationToken) =>
            Results.Ok(new
            {
                server = Environment.MachineName,
                domain = Environment.UserDomainName,
                serviceIdentity = Environment.UserName,
                currentUser = context.User.Identity?.Name,
                isBreakGlassAdmin = context.User.HasClaim(LocalAdminService.BreakGlassClaimType, "true"),
                libreOfficeAvailable = await converter.IsAvailableAsync(cancellationToken),
                https = context.Request.IsHttps,
                adminGroups = groups.AdministratorGroups,
                localAdminUsername = localAdmin.Username,
                restartRequiredForConfigurationChanges = false,
            }))
            .RequireAuthorization("Administrators");

        app.MapGet("/api/admin/audit", async (int? limit, AuditLogService audit, CancellationToken cancellationToken) =>
            Results.Ok(await audit.ReadRecentAsync(limit ?? 100, cancellationToken)))
            .RequireAuthorization("Administrators");

        app.MapGet("/api/admin/ad-trust", (HttpContext context, AuthorizationGroupService authorization) =>
        {
            var groups = authorization.AdministratorGroups
                .Select(group => (Name: group, Purpose: "Administrator"))
                .DistinctBy(group => group.Name, StringComparer.OrdinalIgnoreCase)
                .Select(group =>
                {
                    var resolution = EndpointHelpers.ResolveWindowsAccount(group.Name);
                    return new
                    {
                        group.Name,
                        group.Purpose,
                        resolution.Resolved,
                        resolution.SecurityIdentifier,
                        resolution.Error,
                        currentUserIsMember = context.User.IsInRole(group.Name),
                    };
                })
                .ToArray();

            var usingWindowsAuthentication =
                !context.User.HasClaim(LocalAdminService.BreakGlassClaimType, "true");
            return Results.Ok(new
            {
                machine = Environment.MachineName,
                domain = Environment.UserDomainName,
                authenticationType = context.User.Identity?.AuthenticationType,
                usingWindowsAuthentication,
                allAdministratorGroupsResolved = groups
                    .Where(group => group.Purpose == "Administrator")
                    .All(group => group.Resolved),
                groups,
                guidance = "The Windows host must be joined to or trust the AD domain. Use DOMAIN\\Group names and register an HTTP SPN when clients use a DNS alias.",
            });
        }).RequireAuthorization("Administrators");

        app.MapGet("/api/admin/ldap", async (RuntimeSettingsService settings, CancellationToken cancellationToken) =>
        {
            var profile = await settings.GetLdapSettingsAsync(cancellationToken);
            return Results.Ok(new
            {
                profile.Enabled,
                profile.Host,
                profile.Port,
                profile.UseSsl,
                profile.BaseDn,
                profile.BindUsername,
                passwordStored = await settings.HasLdapBindPasswordAsync(cancellationToken),
            });
        })
            .RequireAuthorization("Administrators");

        app.MapPost("/api/admin/ldap/test", async (
            LdapSettingsUpdate update,
            HttpContext context,
            LdapConnectionService ldap,
            RuntimeSettingsService settings,
            CancellationToken cancellationToken) =>
        {
            if (!EndpointHelpers.IsSafeAdminMutation(context.Request))
                return Results.BadRequest("LDAP testing requires HTTPS or a loopback connection and a same-origin request.");
            var validation = EndpointHelpers.ValidateLdapSettings(update);
            if (validation.Error is not null)
                return Results.BadRequest(validation.Error);
            var password = !string.IsNullOrEmpty(update.Password)
                ? update.Password
                : await settings.GetLdapBindPasswordAsync(cancellationToken);
            if (validation.Settings!.BindUsername.Length > 0 && string.IsNullOrEmpty(password))
                return Results.BadRequest("Enter a bind password or save one with the LDAP profile.");
            var result = await ldap.TestAsync(validation.Settings, password, cancellationToken);
            return result.Success ? Results.Ok(result) : Results.Json(result, statusCode: 422);
        }).RequireAuthorization("Administrators");

        app.MapPost("/api/admin/ldap", async (
            LdapSettingsUpdate update,
            HttpContext context,
            RuntimeSettingsService settings,
            AuditLogService audit,
            CancellationToken cancellationToken) =>
        {
            if (!EndpointHelpers.IsSafeAdminMutation(context.Request))
                return Results.BadRequest("Administrative changes require HTTPS or a loopback connection and a same-origin request.");
            var validation = EndpointHelpers.ValidateLdapSettings(update);
            if (validation.Error is not null)
                return Results.BadRequest(validation.Error);
            await settings.SaveLdapSettingsAsync(validation.Settings!, update.Password, cancellationToken);
            await audit.WriteAsync(context, "ldap-configuration", "success",
                new Dictionary<string, object?>
                {
                    ["enabled"] = validation.Settings!.Enabled,
                    ["host"] = validation.Settings.Host,
                    ["port"] = validation.Settings.Port,
                    ["ssl"] = validation.Settings.UseSsl,
                }, CancellationToken.None);
            return Results.Ok(new
            {
                saved = true,
                passwordStored = await settings.HasLdapBindPasswordAsync(cancellationToken),
            });
        }).RequireAuthorization("Administrators");

        app.MapPost("/api/admin/authentication", async (
            AuthenticationSettingsUpdate update,
            HttpContext context,
            RuntimeSettingsService settings,
            AuthorizationGroupService authorization,
            AdminSessionVersionService adminSessions,
            AuditLogService audit,
            CancellationToken cancellationToken) =>
        {
            if (!EndpointHelpers.IsSafeAdminMutation(context.Request))
                return Results.BadRequest("Administrative changes require HTTPS or a loopback connection and a same-origin request.");

            var newAdmins = EndpointHelpers.NormalizeGroups(update.AdminGroups);
            if (newAdmins.Length == 0)
                return Results.BadRequest("At least one administrator group is required.");

            await settings.SaveAdministratorGroupsAsync(newAdmins, cancellationToken);
            authorization.Update(newAdmins);
            adminSessions.InvalidateAll();
            await audit.WriteAsync(context, "authentication-configuration", "success",
                new Dictionary<string, object?>
                {
                    ["administratorGroupCount"] = newAdmins.Length,
                    ["restartRequired"] = false,
                }, CancellationToken.None);
            return Results.Ok(new { restartRequired = false });
        }).RequireAuthorization("Administrators");

        app.MapGet("/api/banner", async (RuntimeSettingsService settings, CancellationToken cancellationToken) =>
            Results.Ok(new { message = await settings.GetBannerMessageAsync(cancellationToken) }))
            .AllowAnonymous();

        app.MapPost("/api/admin/banner", async (
            BannerUpdate update,
            HttpContext context,
            RuntimeSettingsService settings,
            AuditLogService audit,
            CancellationToken cancellationToken) =>
        {
            if (!EndpointHelpers.IsSafeAdminMutation(context.Request))
                return Results.BadRequest("Administrative changes require HTTPS or a loopback connection and a same-origin request.");

            var message = EndpointHelpers.NormalizeBannerMessage(update.Message);
            if (message.Length > 500)
                return Results.BadRequest("Banner message must be 500 characters or fewer.");

            await settings.SaveBannerMessageAsync(message, cancellationToken);
            await audit.WriteAsync(context, "banner-configuration", "success",
                new Dictionary<string, object?> { ["messageLength"] = message.Length }, cancellationToken);
            return Results.Ok(new { message });
        }).RequireAuthorization("Administrators");

        app.MapPost("/api/admin/local-admin-password", async (
            LocalAdminPasswordUpdate update,
            HttpContext context,
            LocalAdminService localAdmin,
            AuditLogService audit,
            CancellationToken cancellationToken) =>
        {
            if (!EndpointHelpers.IsSafeAdminMutation(context.Request))
                return Results.BadRequest("Administrative changes require HTTPS or a loopback connection and a same-origin request.");

            var newPassword = update.NewPassword ?? string.Empty;
            if (newPassword.Length < 12)
                return Results.BadRequest("The new password must be at least 12 characters.");
            if (newPassword.Length > 256)
                return Results.BadRequest("The new password must be 256 characters or fewer.");

            await localAdmin.ChangePasswordAsync(newPassword, cancellationToken);
            await audit.WriteAsync(context, "local-admin-password-change", "success", cancellationToken: cancellationToken);
            return Results.Ok();
        }).RequireAuthorization("Administrators");
    }
}
