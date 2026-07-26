using System.Buffers;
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
using Microsoft.AspNetCore.WebUtilities;
using System.Threading.RateLimiting;
using OfficeConverter.Services;
using ContentDispositionHeaderValue = Microsoft.Net.Http.Headers.ContentDispositionHeaderValue;
using HeaderUtilities = Microsoft.Net.Http.Headers.HeaderUtilities;
using MediaTypeHeaderValue = Microsoft.Net.Http.Headers.MediaTypeHeaderValue;

const long MaxFileSizeBytes = 50 * 1024 * 1024; // 50 MB per file
const long MaxBatchSizeBytes = 200 * 1024 * 1024; // 200 MB across all files
const int MaxFilesPerRequest = 20;
const long MultipartOverheadAllowanceBytes = 1024 * 1024;
const string ConversionConcurrencyPolicy = "conversion-concurrency";
const string LocalAdminLoginPolicy = "local-admin-login";
const string LocalAdminAuthenticationScheme = "LocalAdmin";
const string AdaptiveAuthenticationScheme = "AdaptiveAuthentication";
const string LocalAdminCookieName = "oc_local_admin";
const string SignedOutCookieName = "oc_signed_out";
const string PublicConversionCookieName = "oc_conversion_session";
const string AdministratorSessionClaimType = "urn:officeconverter:administrator-session";

var builder = WebApplication.CreateBuilder(args);
var hostedBehindIis = !string.IsNullOrEmpty(
    Environment.GetEnvironmentVariable("ASPNETCORE_PORT"));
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
builder.Services.AddSingleton<ConversionJobService>();
builder.Services.AddHostedService(provider => provider.GetRequiredService<ConversionJobService>());
builder.Services.AddSingleton<AuditLogService>();
builder.Services.AddSingleton<RuntimeSettingsService>();
builder.Services.AddSingleton<LocalAdminService>();
builder.Services.AddSingleton<LdapConnectionService>();
var authentication = builder.Services.AddAuthentication(LocalAdminAuthenticationScheme);
authentication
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
            context.Request.Cookies.ContainsKey(SignedOutCookieName)
                ? LocalAdminAuthenticationScheme
                : context.Request.Cookies.ContainsKey(LocalAdminCookieName)
                ? LocalAdminAuthenticationScheme
                : NegotiateDefaults.AuthenticationScheme;
    });
// Read straight from the persisted runtime-settings.json file, if it exists, rather than
// through the merged IConfiguration. .NET's layered JSON config merges arrays by index
// across providers, not by full replacement - if runtime-settings.json ever saves a
// *shorter* AdminGroups array than appsettings.json's default, the extra
// trailing entries from appsettings.json silently survive in the merged result. That
// defeats the whole point of the "remove a group" admin action, so these two settings
// are read as a complete array straight from whichever single file actually owns them.
var runtimeSettingsPath = Path.Combine(dataDirectory, "runtime-settings.json");
var adminGroups = TryReadGroupsFromRuntimeSettings(runtimeSettingsPath, "AdminGroups")
    ?? builder.Configuration.GetSection("Authentication:AdminGroups").Get<string[]>() ?? [];
var authorizationGroups = new AuthorizationGroupService(adminGroups);
builder.Services.AddSingleton(authorizationGroups);
builder.Services.AddAuthorization(options =>
{
    options.FallbackPolicy = new AuthorizationPolicyBuilder()
        .AddAuthenticationSchemes(AdaptiveAuthenticationScheme)
        .RequireAuthenticatedUser()
        .Build();
    options.AddPolicy("Administrators", policy =>
        policy.AddAuthenticationSchemes(LocalAdminAuthenticationScheme)
            .RequireAuthenticatedUser()
            .RequireAssertion(context =>
                context.User.HasClaim(AdministratorSessionClaimType, "true")
                || context.User.HasClaim(LocalAdminService.BreakGlassClaimType, "true")));
});
builder.Services.Configure<FormOptions>(options =>
{
    options.MultipartBodyLengthLimit = MaxBatchSizeBytes + MultipartOverheadAllowanceBytes;
});
if (!hostedBehindIis)
{
    builder.WebHost.ConfigureKestrel(options =>
    {
        options.Limits.MaxRequestBodySize = MaxBatchSizeBytes + MultipartOverheadAllowanceBytes;
        options.ListenAnyIP(builder.Configuration.GetValue("Server:HttpPort", 80));

        var thumbprint = NormalizeThumbprint(builder.Configuration["Server:CertificateThumbprint"]);
        if (!string.IsNullOrEmpty(thumbprint))
        {
            var certificate = FindCertificate(thumbprint);
            options.ListenAnyIP(
                builder.Configuration.GetValue("Server:HttpsPort", 443),
                listen => listen.UseHttps(certificate));
        }
    });
}
builder.Services.AddRateLimiter(options =>
{
    options.AddPolicy(ConversionConcurrencyPolicy, _ =>
        RateLimitPartition.GetConcurrencyLimiter(
            partitionKey: "conversion-upload",
            factory: _ => new ConcurrencyLimiterOptions
            {
                PermitLimit = 4,
                QueueLimit = 20,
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
app.UseExceptionHandler(exceptionApp => exceptionApp.Run(async context =>
{
    context.Response.StatusCode = StatusCodes.Status500InternalServerError;
    await Results.Problem(
        "An unexpected server error occurred.",
        statusCode: StatusCodes.Status500InternalServerError).ExecuteAsync(context);
}));
app.UseAuthentication();
app.UseAuthorization();
app.UseRateLimiter();

app.MapGet("/api/health", (LibreOfficeConversionService converter) =>
    Results.Ok(new { status = converter.IsAvailable ? "ready" : "degraded" }))
    .AllowAnonymous();

app.MapGet("/api/supported-formats", () =>
    Results.Ok(OfficeFormatMap.SupportedExtensions))
    .AllowAnonymous();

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
    if (newAdmins.Length == 0)
        return Results.BadRequest("At least one administrator group is required.");

    await settings.SaveAdministratorGroupsAsync(newAdmins, cancellationToken);
    authorization.Update(newAdmins);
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
    context.Response.Cookies.Delete(SignedOutCookieName);
    await context.SignInAsync(LocalAdminAuthenticationScheme, new ClaimsPrincipal(identity));

    await audit.WriteAsync(context, "local-admin-login", "success", cancellationToken: cancellationToken);
    return Results.Ok(new { username = localAdmin.Username });
}).AllowAnonymous().RequireRateLimiting(LocalAdminLoginPolicy);

app.MapPost("/api/logout", async (HttpContext context, AuditLogService audit) =>
{
    if (!IsSafeAdminMutation(context.Request))
        return Results.BadRequest("Sign-out requires HTTPS or a loopback connection and a same-origin request.");

    await context.SignOutAsync(LocalAdminAuthenticationScheme);
    context.Response.Cookies.Append(
        SignedOutCookieName,
        "1",
        new CookieOptions
        {
            HttpOnly = true,
            SameSite = SameSiteMode.Strict,
            Secure = context.Request.IsHttps,
            MaxAge = TimeSpan.FromHours(8),
            IsEssential = true,
        });
    await audit.WriteAsync(context, "admin-logout", "success", cancellationToken: CancellationToken.None);
    return Results.Ok();
}).RequireAuthorization("Administrators");

app.MapPost("/api/windows-login", async (
    HttpContext context,
    AuthorizationGroupService authorization,
    AuditLogService audit) =>
{
    if (!IsSafeAdminMutation(context.Request))
        return Results.BadRequest("Windows sign-in requires HTTPS or a loopback connection and a same-origin request.");

    var windowsPrincipal = context.User.Identity?.IsAuthenticated == true
        ? context.User
        : (await context.AuthenticateAsync(NegotiateDefaults.AuthenticationScheme)).Principal;
    if (windowsPrincipal?.Identity?.IsAuthenticated != true)
        return Results.Challenge(
            authenticationSchemes: [NegotiateDefaults.AuthenticationScheme]);
    if (!authorization.AdministratorGroups.Any(windowsPrincipal.IsInRole))
    {
        await audit.WriteAsync(context, "windows-admin-login", "forbidden",
            cancellationToken: CancellationToken.None);
        return Results.Forbid();
    }

    var identity = new ClaimsIdentity(LocalAdminAuthenticationScheme);
    identity.AddClaim(new Claim(ClaimTypes.Name, windowsPrincipal.Identity.Name ?? "Windows administrator"));
    identity.AddClaim(new Claim(AdministratorSessionClaimType, "true"));
    await context.SignInAsync(LocalAdminAuthenticationScheme, new ClaimsPrincipal(identity));
    context.Response.Cookies.Delete(SignedOutCookieName);
    await audit.WriteAsync(context, "windows-admin-login", "success",
        cancellationToken: CancellationToken.None);
    return Results.Ok();
}).AllowAnonymous();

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
    HttpContext context,
    ConversionJobService jobs,
    AuditLogService audit,
    CancellationToken cancellationToken) =>
{
    var request = context.Request;
    if (!MediaTypeHeaderValue.TryParse(request.ContentType, out var mediaType)
        || !string.Equals(mediaType.MediaType.Value, "multipart/form-data", StringComparison.OrdinalIgnoreCase)
        || !mediaType.Boundary.HasValue)
        return Results.BadRequest("Expected multipart/form-data with one or more files.");

    string? jobDir = null;
    try
    {
        var owner = GetPublicConversionOwner(context, createSession: true);
        using var reservation = jobs.Reserve(owner);
        jobDir = Path.Combine(Path.GetTempPath(), "OfficeConverter-jobs", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(jobDir);

        var inputs = new List<ConversionJobInput>();
        var totalBytes = 0L;
        var boundary = HeaderUtilities.RemoveQuotes(mediaType.Boundary).Value!;
        var reader = new MultipartReader(boundary, request.Body);
        while (await reader.ReadNextSectionAsync(cancellationToken) is { } section)
        {
            if (!ContentDispositionHeaderValue.TryParse(section.ContentDisposition, out var disposition)
                || !string.Equals(
                    disposition.DispositionType.Value, "form-data", StringComparison.OrdinalIgnoreCase)
                || (!disposition.FileName.HasValue && !disposition.FileNameStar.HasValue))
            {
                await section.Body.CopyToAsync(Stream.Null, cancellationToken);
                continue;
            }
            if (inputs.Count >= MaxFilesPerRequest)
                throw new UploadValidationException(
                    $"Too many files. Maximum is {MaxFilesPerRequest} per request.");

            var submittedName = HeaderUtilities.RemoveQuotes(
                disposition.FileNameStar.HasValue ? disposition.FileNameStar : disposition.FileName).Value ?? string.Empty;
            var safeName = Path.GetFileName(submittedName);
            if (string.IsNullOrWhiteSpace(safeName)
                || safeName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0
                || safeName.EndsWith(' ')
                || safeName.EndsWith('.')
                || IsReservedWindowsFileName(safeName))
                throw new UploadValidationException($"'{submittedName}' has an invalid file name.");

            var ext = Path.GetExtension(safeName);
            if (!OfficeFormatMap.TryGetTargetFormat(ext, out var targetFormat))
                throw new UploadValidationException(
                    $"'{submittedName}' has an unsupported extension '{ext}'.");

            // A unique disk name prevents source files with the same stem from producing
            // colliding LibreOffice outputs when several files are converted as one batch.
            var inputPath = Path.Combine(jobDir, Guid.NewGuid().ToString("N") + ext);
            var upload = await CopyUploadAsync(
                section.Body, inputPath, totalBytes, MaxFileSizeBytes, MaxBatchSizeBytes, cancellationToken);
            totalBytes += upload.Length;
            if (upload.Length == 0)
                throw new UploadValidationException($"'{submittedName}' is empty.");
            if (!OfficeFileSignature.MatchesSupportedContainer(ext, upload.Header))
                throw new UploadValidationException(
                    $"'{safeName}' does not contain a recognized legacy Office document.");

            var displayName = Path.GetFileNameWithoutExtension(safeName) + "." + targetFormat;
            inputs.Add(new ConversionJobInput(displayName, inputPath, targetFormat!));
        }

        if (inputs.Count == 0)
            throw new UploadValidationException("No files were submitted.");

        var job = jobs.Enqueue(reservation, jobDir, inputs);
        jobDir = null; // Ownership transferred to the background job service.
        await audit.WriteAsync(context, "conversion-job", "queued",
            new Dictionary<string, object?> { ["jobId"] = job.Id, ["fileCount"] = inputs.Count },
            CancellationToken.None);
        return Results.Accepted($"/api/conversion-jobs/{job.Id}", job);
    }
    catch (UploadValidationException ex)
    {
        return Results.BadRequest(ex.Message);
    }
    catch (ConversionQueueFullException)
    {
        await audit.WriteAsync(context, "conversion-job", "queue-full",
            cancellationToken: CancellationToken.None);
        return Results.Problem(
            "The conversion queue is full. Try again later.",
            statusCode: StatusCodes.Status429TooManyRequests);
    }
    catch (ConversionJobLimitException)
    {
        await audit.WriteAsync(context, "conversion-job", "user-limit",
            cancellationToken: CancellationToken.None);
        return Results.Problem(
            "You already have an active conversion job. Download or cancel it before submitting another.",
            statusCode: StatusCodes.Status429TooManyRequests);
    }
    finally
    {
        if (jobDir is not null)
            try { Directory.Delete(jobDir, recursive: true); } catch { /* best effort */ }
    }
}).AllowAnonymous().RequireRateLimiting(ConversionConcurrencyPolicy);

app.MapGet("/api/conversion-jobs/{id:guid}", (
    Guid id,
    HttpContext context,
    ConversionJobService jobs) =>
{
    var owner = GetPublicConversionOwner(context, createSession: false);
    var job = jobs.Get(id, owner);
    return job is null ? Results.NotFound() : Results.Ok(job);
}).AllowAnonymous();

app.MapGet("/api/conversion-jobs/{id:guid}/download", (
    Guid id,
    HttpContext context,
    ConversionJobService jobs) =>
{
    var owner = GetPublicConversionOwner(context, createSession: false);
    var download = jobs.BeginDownload(id, owner);
    if (download is null)
        return Results.NotFound();
    context.Response.RegisterForDispose(new CallbackDisposable(() => jobs.FinishDownload(id)));
    return Results.File(download.Path, download.ContentType, download.FileName);
}).AllowAnonymous();

app.MapDelete("/api/conversion-jobs/{id:guid}", (
    Guid id,
    HttpContext context,
    ConversionJobService jobs) =>
{
    var owner = GetPublicConversionOwner(context, createSession: false);
    return jobs.Cancel(id, owner) ? Results.NoContent() : Results.NotFound();
}).AllowAnonymous();

app.Run();

static async Task<UploadedFile> CopyUploadAsync(
    Stream source,
    string destination,
    long existingBatchBytes,
    long maximumFileBytes,
    long maximumBatchBytes,
    CancellationToken cancellationToken)
{
    var buffer = ArrayPool<byte>.Shared.Rent(64 * 1024);
    var header = new byte[8];
    var length = 0L;
    var headerLength = 0;
    try
    {
        await using var output = new FileStream(
            destination,
            FileMode.CreateNew,
            FileAccess.Write,
            FileShare.None,
            buffer.Length,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        int bytesRead;
        while ((bytesRead = await source.ReadAsync(buffer, cancellationToken)) > 0)
        {
            length += bytesRead;
            if (length > maximumFileBytes)
                throw new UploadValidationException(
                    $"A file exceeds the {maximumFileBytes / (1024 * 1024)} MB limit.");
            if (existingBatchBytes + length > maximumBatchBytes)
                throw new UploadValidationException(
                    $"The combined file size exceeds the {maximumBatchBytes / (1024 * 1024)} MB batch limit.");
            if (headerLength < header.Length)
            {
                var copyLength = Math.Min(bytesRead, header.Length - headerLength);
                buffer.AsSpan(0, copyLength).CopyTo(header.AsSpan(headerLength));
                headerLength += copyLength;
            }
            await output.WriteAsync(buffer.AsMemory(0, bytesRead), cancellationToken);
        }
        return new UploadedFile(length, header.AsSpan(0, headerLength).ToArray());
    }
    finally
    {
        ArrayPool<byte>.Shared.Return(buffer);
    }
}

static string GetPublicConversionOwner(HttpContext context, bool createSession)
{
    if (context.Request.Cookies.TryGetValue(PublicConversionCookieName, out var existing)
        && Guid.TryParseExact(existing, "N", out _))
        return existing;

    if (!createSession)
        return string.Empty;

    var session = Guid.NewGuid().ToString("N");
    context.Response.Cookies.Append(
        PublicConversionCookieName,
        session,
        new CookieOptions
        {
            HttpOnly = true,
            SameSite = SameSiteMode.Strict,
            Secure = context.Request.IsHttps,
            MaxAge = TimeSpan.FromHours(8),
            IsEssential = true,
        });
    return session;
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

public sealed record AuthenticationSettingsUpdate(string[]? AdminGroups);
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
public sealed record UploadedFile(long Length, byte[] Header);

public sealed class UploadValidationException(string message) : Exception(message);

public sealed class CallbackDisposable(Action callback) : IDisposable
{
    public void Dispose() => callback();
}
