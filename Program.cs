using System.IO.Compression;
using System.Net;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Security.Principal;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authentication.Negotiate;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http.Features;
using System.Threading.RateLimiting;
using OfficeConverter.Services;

const long MaxFileSizeBytes = 50 * 1024 * 1024; // 50 MB per file
const int MaxFilesPerRequest = 20;
const long MultipartOverheadAllowanceBytes = 1024 * 1024;
const string ConversionConcurrencyPolicy = "conversion-concurrency";
const string LocalAdminLoginPolicy = "local-admin-login";
const string LocalAdminAuthenticationScheme = "LocalAdmin";
const string AdaptiveAuthenticationScheme = "AdaptiveAuthentication";
const string LocalAdminCookieName = "oc_local_admin";

var builder = WebApplication.CreateBuilder(args);
builder.Configuration.AddJsonFile("runtime-settings.json", optional: true, reloadOnChange: false);
var configuredDataDirectory = builder.Configuration["Server:DataDirectory"] ?? "data";
var dataDirectory = Path.IsPathRooted(configuredDataDirectory)
    ? configuredDataDirectory
    : Path.Combine(builder.Environment.ContentRootPath, configuredDataDirectory);
builder.Configuration.AddJsonFile(
    Path.Combine(dataDirectory, "runtime-settings.json"),
    optional: true,
    reloadOnChange: false);
builder.Host.UseWindowsService(options => options.ServiceName = "Office Converter");

builder.Services.AddSingleton<LibreOfficeConversionService>();
builder.Services.AddSingleton<AuditLogService>();
builder.Services.AddSingleton<RuntimeSettingsService>();
builder.Services.AddSingleton<LocalAdminService>();
builder.Services.AddSingleton<LdapConnectionService>();
builder.Services
    .AddAuthentication(NegotiateDefaults.AuthenticationScheme)
    .AddNegotiate()
    .AddCookie(LocalAdminAuthenticationScheme, options =>
    {
        // Break-glass sign-in only; day-to-day access is Windows Integrated Auth via
        // Negotiate above. This scheme is never the default, so it has no effect unless
        // an endpoint's authorization policy explicitly opts into checking it too.
        options.Cookie.Name = LocalAdminCookieName;
        options.Cookie.HttpOnly = true;
        options.Cookie.SameSite = SameSiteMode.Strict;
        options.Cookie.SecurePolicy = CookieSecurePolicy.SameAsRequest;
        options.ExpireTimeSpan = TimeSpan.FromHours(8);
        options.SlidingExpiration = true;
        // This is a JSON API, not a page-based app - a 401/403 beats a redirect to a
        // login page that doesn't exist for API callers.
        options.Events.OnRedirectToLogin = context =>
        {
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            return Task.CompletedTask;
        };
        options.Events.OnRedirectToAccessDenied = context =>
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            return Task.CompletedTask;
        };
    })
    .AddPolicyScheme(AdaptiveAuthenticationScheme, AdaptiveAuthenticationScheme, options =>
    {
        // A valid break-glass browser session must never probe or challenge Negotiate as
        // well. Doing both can cause Windows credential UI (including smart-card prompts)
        // even though the local-admin cookie is sufficient for the request.
        options.ForwardDefaultSelector = context =>
            context.Request.Cookies.ContainsKey(LocalAdminCookieName)
                ? LocalAdminAuthenticationScheme
                : NegotiateDefaults.AuthenticationScheme;
    });
// Read straight from the persisted runtime-settings.json file, if it exists, rather than
// through the merged IConfiguration. .NET's layered JSON config merges arrays by index
// across providers, not by full replacement - if runtime-settings.json ever saves a
// *shorter* AdminGroups/UserGroups array than appsettings.json's default, the extra
// trailing entries from appsettings.json silently survive in the merged result. That
// defeats the whole point of the "remove a group" admin action, so these two settings
// are read as a complete array straight from whichever single file actually owns them.
var runtimeSettingsPath = Path.Combine(dataDirectory, "runtime-settings.json");
var adminGroups = TryReadGroupsFromRuntimeSettings(runtimeSettingsPath, "AdminGroups")
    ?? builder.Configuration.GetSection("Authentication:AdminGroups").Get<string[]>() ?? [];
var userGroups = TryReadGroupsFromRuntimeSettings(runtimeSettingsPath, "UserGroups")
    ?? builder.Configuration.GetSection("Authentication:UserGroups").Get<string[]>() ?? [];
var authorizationGroups = new AuthorizationGroupService(adminGroups, userGroups);
builder.Services.AddSingleton(authorizationGroups);
builder.Services.AddAuthorization(options =>
{
    options.FallbackPolicy = new AuthorizationPolicyBuilder()
        .AddAuthenticationSchemes(AdaptiveAuthenticationScheme)
        .RequireAuthenticatedUser()
        .Build();
    options.AddPolicy("Administrators", policy =>
        policy.AddAuthenticationSchemes(AdaptiveAuthenticationScheme)
            .RequireAssertion(context =>
                authorizationGroups.AdministratorGroups.Any(group => context.User.IsInRole(group))
                || context.User.HasClaim(LocalAdminService.BreakGlassClaimType, "true")));
    options.AddPolicy("Users", policy =>
        policy.AddAuthenticationSchemes(AdaptiveAuthenticationScheme)
            .RequireAssertion(context =>
                authorizationGroups.UserGroups.Length == 0
                || authorizationGroups.UserGroups.Any(group => context.User.IsInRole(group))
                || context.User.HasClaim(LocalAdminService.BreakGlassClaimType, "true")));
});
builder.Services.Configure<FormOptions>(options =>
{
    options.MultipartBodyLengthLimit =
        MaxFileSizeBytes * MaxFilesPerRequest + MultipartOverheadAllowanceBytes;
});
builder.WebHost.ConfigureKestrel(options =>
{
    options.Limits.MaxRequestBodySize =
        MaxFileSizeBytes * MaxFilesPerRequest + MultipartOverheadAllowanceBytes;
    options.ListenAnyIP(builder.Configuration.GetValue("Server:HttpPort", 5000));

    var thumbprint = NormalizeThumbprint(builder.Configuration["Server:CertificateThumbprint"]);
    if (!string.IsNullOrEmpty(thumbprint))
    {
        var certificate = FindCertificate(thumbprint);
        options.ListenAnyIP(
            builder.Configuration.GetValue("Server:HttpsPort", 5443),
            listen => listen.UseHttps(certificate));
    }
});
builder.Services.AddRateLimiter(options =>
{
    options.AddPolicy(ConversionConcurrencyPolicy, _ =>
        RateLimitPartition.GetConcurrencyLimiter(
            partitionKey: "conversion",
            factory: _ => new ConcurrencyLimiterOptions
            {
                PermitLimit = 4,
                QueueLimit = 8,
                QueueProcessingOrder = QueueProcessingOrder.OldestFirst,
            }));
    // The break-glass password is a strong random string, so brute force is already
    // impractical, but a per-IP cap keeps the login endpoint from being hammered.
    options.AddPolicy(LocalAdminLoginPolicy, httpContext =>
        RateLimitPartition.GetFixedWindowLimiter(
            partitionKey: httpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown",
            factory: _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = 10,
                Window = TimeSpan.FromMinutes(15),
                QueueLimit = 0,
            }));
    options.RejectionStatusCode = StatusCodes.Status503ServiceUnavailable;
});

var app = builder.Build();
var redirectToHttps = builder.Configuration.GetValue("Server:RedirectToHttps", false);
await app.Services.GetRequiredService<LocalAdminService>().EnsureProvisionedAsync(CancellationToken.None);

app.Use(async (context, next) =>
{
    context.Response.Headers.XContentTypeOptions = "nosniff";
    context.Response.Headers.XFrameOptions = "DENY";
    context.Response.Headers["Referrer-Policy"] = "no-referrer";
    context.Response.Headers.ContentSecurityPolicy =
        "default-src 'self'; style-src 'self' 'unsafe-inline'; script-src 'self'; object-src 'none'; base-uri 'none'; frame-ancestors 'none'";
    context.Response.Headers["Permissions-Policy"] = "camera=(), microphone=(), geolocation=()";
    context.Response.Headers.CacheControl = "no-store";
    if (context.Request.IsHttps)
        context.Response.Headers.StrictTransportSecurity = "max-age=31536000";
    await next();
});
if (redirectToHttps)
    app.UseHttpsRedirection();
app.UseDefaultFiles();
app.UseStaticFiles();
app.UseExceptionHandler(exceptionApp => exceptionApp.Run(async context =>
{
    context.Response.StatusCode = StatusCodes.Status500InternalServerError;
    await Results.Problem(
        "An unexpected server error occurred.",
        statusCode: StatusCodes.Status500InternalServerError).ExecuteAsync(context);
}));
app.Use(async (context, next) =>
{
    await next();
    if (context.Request.Path.StartsWithSegments("/api")
        && context.Response.StatusCode >= 400)
    {
        var audit = context.RequestServices.GetRequiredService<AuditLogService>();
        await audit.WriteAsync(
            context,
            context.Response.StatusCode is 401 or 403 ? "authorization" : "api-request",
            $"http-{context.Response.StatusCode}",
            cancellationToken: CancellationToken.None);
    }
});
app.UseRateLimiter();
app.UseAuthentication();
app.UseAuthorization();

app.MapGet("/api/health", (LibreOfficeConversionService converter) =>
    Results.Ok(new { status = converter.IsAvailable ? "ready" : "degraded" }))
    .AllowAnonymous();

app.MapGet("/api/supported-formats", () =>
    Results.Ok(OfficeFormatMap.SupportedExtensions));

app.MapGet("/api/me", (HttpContext context) =>
    Results.Ok(new
    {
        name = context.User.Identity?.Name,
        authenticationType = context.User.Identity?.AuthenticationType,
        isAdministrator = authorizationGroups.AdministratorGroups.Any(context.User.IsInRole)
            || context.User.HasClaim(LocalAdminService.BreakGlassClaimType, "true"),
        isBreakGlassAdmin = context.User.HasClaim(LocalAdminService.BreakGlassClaimType, "true"),
    }));

app.MapGet("/api/admin/status", (HttpContext context, LibreOfficeConversionService converter, LocalAdminService localAdmin, AuthorizationGroupService groups) =>
    Results.Ok(new
    {
        server = Environment.MachineName,
        domain = Environment.UserDomainName,
        serviceIdentity = Environment.UserName,
        currentUser = context.User.Identity?.Name,
        isBreakGlassAdmin = context.User.HasClaim(LocalAdminService.BreakGlassClaimType, "true"),
        libreOfficeAvailable = converter.IsAvailable,
        https = context.Request.IsHttps,
        adminGroups = groups.AdministratorGroups,
        userGroups = groups.UserGroups,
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
        .Concat(authorization.UserGroups.Select(group => (Name: group, Purpose: "Converter user")))
        .DistinctBy(group => group.Name, StringComparer.OrdinalIgnoreCase)
        .Select(group =>
        {
            var resolution = ResolveWindowsAccount(group.Name);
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
    if (!IsSafeAdminMutation(context.Request))
        return Results.BadRequest("LDAP testing requires HTTPS or a loopback connection and a same-origin request.");
    var validation = ValidateLdapSettings(update);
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
    if (!IsSafeAdminMutation(context.Request))
        return Results.BadRequest("Administrative changes require HTTPS or a loopback connection and a same-origin request.");
    var validation = ValidateLdapSettings(update);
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

app.MapPost("/api/admin/certificate", async (
    HttpContext context,
    RuntimeSettingsService settings,
    AuditLogService audit,
    CancellationToken cancellationToken) =>
{
    if (!IsSafeAdminMutation(context.Request))
        return Results.BadRequest("Administrative changes require HTTPS or a loopback connection and a same-origin request.");
    if (!context.Request.HasFormContentType)
        return Results.BadRequest("Expected a multipart form containing a PFX certificate.");

    var form = await context.Request.ReadFormAsync(cancellationToken);
    var pfx = form.Files.GetFile("certificate");
    if (pfx is null || pfx.Length is <= 0 or > 10 * 1024 * 1024)
        return Results.BadRequest("Provide a PFX certificate no larger than 10 MB.");

    await using var buffer = new MemoryStream((int)pfx.Length);
    await pfx.CopyToAsync(buffer, cancellationToken);
    X509Certificate2 certificate;
    try
    {
        certificate = new X509Certificate2(
            buffer.ToArray(),
            form["password"].ToString(),
            X509KeyStorageFlags.UserKeySet | X509KeyStorageFlags.PersistKeySet);
    }
    catch (Exception ex) when (ex is CryptographicException or ArgumentException)
    {
        return Results.BadRequest("The PFX or its password is invalid.");
    }

    using (certificate)
    {
        if (!certificate.HasPrivateKey)
            return Results.BadRequest("The certificate does not contain a private key.");
        if (DateTime.UtcNow < certificate.NotBefore.ToUniversalTime()
            || DateTime.UtcNow > certificate.NotAfter.ToUniversalTime())
            return Results.BadRequest("The certificate is not currently valid.");
        var eku = certificate.Extensions.OfType<X509EnhancedKeyUsageExtension>().FirstOrDefault();
        if (eku is not null && !eku.EnhancedKeyUsages.Cast<Oid>()
                .Any(oid => oid.Value == "1.3.6.1.5.5.7.3.1"))
            return Results.BadRequest("The certificate is not valid for TLS server authentication.");

        using var store = new X509Store(StoreName.My, StoreLocation.CurrentUser);
        store.Open(OpenFlags.ReadWrite);
        var certificateAlreadyInstalled = store.Certificates.Find(
            X509FindType.FindByThumbprint,
            certificate.Thumbprint,
            validOnly: false).Count > 0;
        store.Add(certificate);
        try
        {
            await settings.SaveServerCertificateAsync(
                certificate.Thumbprint,
                redirectToHttps: true,
                cancellationToken);
        }
        catch
        {
            try
            {
                if (!certificateAlreadyInstalled)
                    store.Remove(certificate);
            }
            catch { /* Preserve the original persistence failure. */ }
            throw;
        }
        await audit.WriteAsync(context, "certificate-configuration", "success",
            new Dictionary<string, object?>
            {
                ["thumbprintSuffix"] = certificate.Thumbprint[^8..],
                ["restartRequired"] = true,
            }, CancellationToken.None);
    }

    return Results.Ok(new { restartRequired = true });
}).RequireAuthorization("Administrators");

app.MapPost("/api/admin/authentication", async (
    AuthenticationSettingsUpdate update,
    HttpContext context,
    RuntimeSettingsService settings,
    AuthorizationGroupService authorization,
    AuditLogService audit,
    CancellationToken cancellationToken) =>
{
    if (!IsSafeAdminMutation(context.Request))
        return Results.BadRequest("Administrative changes require HTTPS or a loopback connection and a same-origin request.");

    var newAdmins = NormalizeGroups(update.AdminGroups);
    var newUsers = NormalizeGroups(update.UserGroups);
    if (newAdmins.Length == 0)
        return Results.BadRequest("At least one administrator group is required.");

    await settings.SaveGroupsAsync(newAdmins, newUsers, cancellationToken);
    authorization.Update(newAdmins, newUsers);
    await audit.WriteAsync(context, "authentication-configuration", "success",
        new Dictionary<string, object?>
        {
            ["administratorGroupCount"] = newAdmins.Length,
            ["userGroupCount"] = newUsers.Length,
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
    if (!IsSafeAdminMutation(context.Request))
        return Results.BadRequest("Administrative changes require HTTPS or a loopback connection and a same-origin request.");

    var message = NormalizeBannerMessage(update.Message);
    if (message.Length > 500)
        return Results.BadRequest("Banner message must be 500 characters or fewer.");

    await settings.SaveBannerMessageAsync(message, cancellationToken);
    await audit.WriteAsync(context, "banner-configuration", "success",
        new Dictionary<string, object?> { ["messageLength"] = message.Length }, cancellationToken);
    return Results.Ok(new { message });
}).RequireAuthorization("Administrators");

app.MapPost("/api/local-admin/login", async (
    LocalAdminLoginRequest request,
    HttpContext context,
    LocalAdminService localAdmin,
    AuditLogService audit,
    CancellationToken cancellationToken) =>
{
    if (!IsSafeAdminMutation(context.Request))
        return Results.BadRequest("Sign-in requires HTTPS or a loopback connection and a same-origin request.");

    var username = request.Username ?? string.Empty;
    var password = request.Password ?? string.Empty;
    var verified = await localAdmin.VerifyPasswordAsync(username, password, cancellationToken);
    if (!verified)
    {
        await audit.WriteAsync(context, "local-admin-login", "failure",
            new Dictionary<string, object?> { ["username"] = username }, CancellationToken.None);
        return Results.Unauthorized();
    }

    var identity = new ClaimsIdentity(LocalAdminAuthenticationScheme);
    identity.AddClaim(new Claim(ClaimTypes.Name, localAdmin.Username));
    identity.AddClaim(new Claim(LocalAdminService.BreakGlassClaimType, "true"));
    await context.SignInAsync(LocalAdminAuthenticationScheme, new ClaimsPrincipal(identity));

    await audit.WriteAsync(context, "local-admin-login", "success", cancellationToken: cancellationToken);
    return Results.Ok(new { username = localAdmin.Username });
}).AllowAnonymous().RequireRateLimiting(LocalAdminLoginPolicy);

app.MapPost("/api/local-admin/logout", async (HttpContext context, AuditLogService audit) =>
{
    if (!IsSafeAdminMutation(context.Request))
        return Results.BadRequest("Sign-out requires HTTPS or a loopback connection and a same-origin request.");

    await context.SignOutAsync(LocalAdminAuthenticationScheme);
    await audit.WriteAsync(context, "local-admin-logout", "success", cancellationToken: CancellationToken.None);
    return Results.Ok();
}).RequireAuthorization("Administrators");

app.MapPost("/api/admin/local-admin-password", async (
    LocalAdminPasswordUpdate update,
    HttpContext context,
    LocalAdminService localAdmin,
    AuditLogService audit,
    CancellationToken cancellationToken) =>
{
    if (!IsSafeAdminMutation(context.Request))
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

app.MapPost("/api/convert", async (
    HttpRequest request,
    LibreOfficeConversionService converter,
    AuditLogService audit,
    CancellationToken cancellationToken) =>
{
    if (!request.HasFormContentType)
        return Results.BadRequest("Expected multipart/form-data with one or more files.");

    var form = await request.ReadFormAsync(cancellationToken);
    var files = form.Files;

    if (files.Count == 0)
        return Results.BadRequest("No files were submitted.");
    if (files.Count > MaxFilesPerRequest)
        return Results.BadRequest($"Too many files. Maximum is {MaxFilesPerRequest} per request.");

    // Validate everything up front, before touching disk, so a bad file in a batch
    // fails cheaply instead of after we've already spent a LibreOffice process on
    // earlier files in the same request.
    var safeNames = new string[files.Count];
    for (var i = 0; i < files.Count; i++)
    {
        var file = files[i];
        if (file.Length == 0)
            return Results.BadRequest($"'{file.FileName}' is empty.");
        if (file.Length > MaxFileSizeBytes)
            return Results.BadRequest($"'{file.FileName}' exceeds the {MaxFileSizeBytes / (1024 * 1024)} MB limit.");

        var safeName = Path.GetFileName(file.FileName);
        if (string.IsNullOrWhiteSpace(safeName)
            || safeName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0
            || safeName.EndsWith(' ')
            || safeName.EndsWith('.')
            || IsReservedWindowsFileName(safeName))
            return Results.BadRequest($"'{file.FileName}' has an invalid file name.");

        var ext = Path.GetExtension(safeName);
        if (!OfficeFormatMap.TryGetTargetFormat(ext, out _))
            return Results.BadRequest($"'{file.FileName}' has an unsupported extension '{ext}'.");

        safeNames[i] = safeName;
    }

    var jobDir = Path.Combine(Path.GetTempPath(), "OfficeConverter-jobs", Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(jobDir);

    // Responses below stream converted files straight from disk (see Results.File(path, ...))
    // rather than buffering them into memory, so cleanup can't happen in a `finally` here -
    // that would run before the response body is actually written. Deferring to
    // Response.OnCompleted ties cleanup to when the client has actually finished
    // receiving the file, and still runs on every exit path (including exceptions).
    request.HttpContext.Response.OnCompleted(() =>
    {
        try { Directory.Delete(jobDir, recursive: true); } catch { /* best effort cleanup */ }
        return Task.CompletedTask;
    });

    try
    {
        var convertedPaths = new List<(string DisplayName, string Path)>();

        for (var i = 0; i < files.Count; i++)
        {
            var file = files[i];
            var safeName = safeNames[i];
            var ext = Path.GetExtension(safeName);
            OfficeFormatMap.TryGetTargetFormat(ext, out var targetFormat);

            var fileScratchDir = Path.Combine(jobDir, Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(fileScratchDir);
            var inputPath = Path.Combine(fileScratchDir, safeName);

            await using (var stream = File.Create(inputPath))
            {
                await file.CopyToAsync(stream, cancellationToken);
            }

            var header = new byte[8];
            int bytesRead;
            await using (var verifyStream = File.OpenRead(inputPath))
            {
                bytesRead = await verifyStream.ReadAsync(header.AsMemory(0, header.Length), cancellationToken);
            }
            if (!OfficeFileSignature.MatchesSupportedContainer(ext, header.AsSpan(0, bytesRead)))
                return Results.BadRequest($"'{safeName}' does not contain a recognized legacy Office document.");

            try
            {
                var convertedPath = await converter.ConvertAsync(inputPath, targetFormat!, cancellationToken);
                var displayName = Path.GetFileNameWithoutExtension(safeName) + "." + targetFormat;
                convertedPaths.Add((displayName, convertedPath));
            }
            catch (ConversionFailedException ex)
            {
                return Results.Problem($"Failed to convert '{safeName}': {ex.Message}", statusCode: 422);
            }
        }

        if (convertedPaths.Count == 1)
        {
            var (displayName, path) = convertedPaths[0];
            await audit.WriteAsync(request.HttpContext, "conversion", "success",
                new Dictionary<string, object?> { ["fileCount"] = 1 }, cancellationToken);
            return Results.File(path, "application/octet-stream", displayName);
        }

        var zipPath = Path.Combine(jobDir, "converted-files.zip");
        using (var zipFileStream = File.Create(zipPath))
        using (var archive = new ZipArchive(zipFileStream, ZipArchiveMode.Create))
        {
            var usedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var (displayName, path) in convertedPaths)
            {
                archive.CreateEntryFromFile(path, MakeUniqueEntryName(displayName, usedNames));
            }
        }

        await audit.WriteAsync(request.HttpContext, "conversion", "success",
            new Dictionary<string, object?> { ["fileCount"] = convertedPaths.Count }, cancellationToken);
        return Results.File(zipPath, "application/zip", "converted-files.zip");
    }
    catch (LibreOfficeNotFoundException)
    {
        await audit.WriteAsync(request.HttpContext, "conversion", "engine-unavailable",
            cancellationToken: CancellationToken.None);
        return Results.Problem("The conversion engine is not available on this server.", statusCode: 503);
    }
}).RequireAuthorization("Users").RequireRateLimiting(ConversionConcurrencyPolicy);

app.Run();

static string MakeUniqueEntryName(string desiredName, HashSet<string> usedNames)
{
    if (usedNames.Add(desiredName))
        return desiredName;

    var stem = Path.GetFileNameWithoutExtension(desiredName);
    var ext = Path.GetExtension(desiredName);
    for (var suffix = 2; ; suffix++)
    {
        var candidate = $"{stem} ({suffix}){ext}";
        if (usedNames.Add(candidate))
            return candidate;
    }
}

static bool IsReservedWindowsFileName(string fileName)
{
    var stem = Path.GetFileNameWithoutExtension(fileName).TrimEnd(' ', '.');
    if (stem.Length == 0)
        return true;

    return stem.Equals("CON", StringComparison.OrdinalIgnoreCase)
        || stem.Equals("PRN", StringComparison.OrdinalIgnoreCase)
        || stem.Equals("AUX", StringComparison.OrdinalIgnoreCase)
        || stem.Equals("NUL", StringComparison.OrdinalIgnoreCase)
        || (stem.Length == 4
            && (stem.StartsWith("COM", StringComparison.OrdinalIgnoreCase)
                || stem.StartsWith("LPT", StringComparison.OrdinalIgnoreCase))
            && stem[3] is >= '1' and <= '9');
}

static string[]? TryReadGroupsFromRuntimeSettings(string runtimeSettingsPath, string propertyName)
{
    if (!File.Exists(runtimeSettingsPath))
        return null;
    try
    {
        using var document = JsonDocument.Parse(File.ReadAllText(runtimeSettingsPath));
        if (document.RootElement.TryGetProperty("Authentication", out var authentication)
            && authentication.TryGetProperty(propertyName, out var groups)
            && groups.ValueKind == JsonValueKind.Array)
        {
            return groups.EnumerateArray()
                .Select(element => element.GetString())
                .Where(value => value is not null)
                .Select(value => value!)
                .ToArray();
        }
    }
    catch (JsonException)
    {
        // Fall back to the appsettings.json default below.
    }
    return null;
}

static (bool Resolved, string? SecurityIdentifier, string? Error) ResolveWindowsAccount(string accountName)
{
    if (!OperatingSystem.IsWindows())
        return (false, null, "AD account resolution is available only on Windows.");

    try
    {
        var account = new NTAccount(accountName);
        var sid = (SecurityIdentifier)account.Translate(typeof(SecurityIdentifier));
        return (true, sid.Value, null);
    }
    catch (IdentityNotMappedException)
    {
        return (false, null, "The group could not be resolved by Windows.");
    }
    catch (SystemException)
    {
        return (false, null, "The domain controller or local security authority was unavailable.");
    }
}

static (DirectoryLdapSettings? Settings, string? Error) ValidateLdapSettings(LdapSettingsUpdate update)
{
    var host = (update.Host ?? string.Empty).Trim();
    var baseDn = (update.BaseDn ?? string.Empty).Trim();
    var bindUsername = (update.BindUsername ?? string.Empty).Trim();
    var port = update.Port ?? (update.UseSsl ? 636 : 389);
    if (host.Length is < 1 or > 255 || host.Any(char.IsWhiteSpace))
        return (null, "Enter a valid LDAP server host name.");
    if (port is < 1 or > 65535)
        return (null, "Enter a valid LDAP port.");
    if (baseDn.Length is < 3 or > 1024 || !baseDn.Contains('='))
        return (null, "Enter a valid base DN, such as DC=example,DC=com.");
    if (bindUsername.Length > 512)
        return (null, "The bind username is too long.");
    if (!update.UseSsl && bindUsername.Length > 0)
        return (null, "Explicit bind credentials require LDAPS.");
    return (new DirectoryLdapSettings(update.Enabled, host, port, update.UseSsl, baseDn, bindUsername), null);
}

static string NormalizeThumbprint(string? thumbprint) =>
    new((thumbprint ?? string.Empty).Where(char.IsAsciiHexDigit).ToArray());

static X509Certificate2 FindCertificate(string thumbprint)
{
    using var store = new X509Store(StoreName.My, StoreLocation.CurrentUser);
    store.Open(OpenFlags.ReadOnly);
    // validOnly: false - the upload endpoint (/api/admin/certificate) only checks for a
    // private key, validity window, and server-auth EKU, not chain trust, so self-signed
    // certificates (the obvious first choice on an internal tool) are accepted there. If
    // this lookup used validOnly: true, such a certificate would upload successfully and
    // then crash the whole app on the next restart when Kestrel can't find it here -
    // taking down HTTP too, with no running admin console left to undo it.
    var matches = store.Certificates.Find(
        X509FindType.FindByThumbprint,
        thumbprint,
        validOnly: false);
    return matches.Count > 0
        ? new X509Certificate2(matches[0])
        : throw new InvalidOperationException(
            $"Configured HTTPS certificate '{thumbprint}' was not found in CurrentUser\\My.");
}

static bool IsSafeAdminMutation(HttpRequest request)
{
    if (!request.IsHttps)
    {
        var remoteIsLoopback = IPAddress.IsLoopback(
            request.HttpContext.Connection.RemoteIpAddress ?? IPAddress.None);
        var hostIsLoopback = string.Equals(request.Host.Host, "localhost", StringComparison.OrdinalIgnoreCase)
            || (IPAddress.TryParse(request.Host.Host, out var hostAddress)
                && IPAddress.IsLoopback(hostAddress));
        if (!remoteIsLoopback || !hostIsLoopback)
            return false;
    }
    if (!request.Headers.TryGetValue("Origin", out var origins))
        return false;
    return origins.Count == 1
        && Uri.TryCreate(origins[0], UriKind.Absolute, out var origin)
        && string.Equals(origin.Scheme, request.Scheme, StringComparison.OrdinalIgnoreCase)
        && string.Equals(origin.Authority, request.Host.Value, StringComparison.OrdinalIgnoreCase);
}

static string[] NormalizeGroups(string[]? groups) =>
    (groups ?? [])
        .Select(group => group.Trim())
        .Where(group => group.Length is > 0 and <= 256 && !group.Any(char.IsControl))
        .Distinct(StringComparer.OrdinalIgnoreCase)
        .Take(50)
        .ToArray();

static string NormalizeBannerMessage(string? message) =>
    new((message ?? string.Empty).Trim().Where(c => !char.IsControl(c) || c is '\n' or '\t').ToArray());

public sealed record AuthenticationSettingsUpdate(string[]? AdminGroups, string[]? UserGroups);
public sealed record LdapSettingsUpdate(
    bool Enabled,
    string? Host,
    int? Port,
    bool UseSsl,
    string? BaseDn,
    string? BindUsername,
    string? Password);
public sealed record BannerUpdate(string? Message);
public sealed record LocalAdminLoginRequest(string? Username, string? Password);
public sealed record LocalAdminPasswordUpdate(string? NewPassword);
