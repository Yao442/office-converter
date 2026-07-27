using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authentication.Negotiate;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http.Features;
using System.Threading.RateLimiting;
using OfficeConverter;
using OfficeConverter.Services;
using static OfficeConverter.AuthConstants;

const string ConversionConcurrencyPolicy = "conversion-concurrency";
const string LocalAdminLoginPolicy = "local-admin-login";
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
builder.Services.AddSingleton<LibreOfficeConversionService>();
builder.Services.AddSingleton<ConversionWorkDirectory>();
builder.Services.AddSingleton<ConversionResultsDirectory>();
builder.Services.AddSingleton<ConversionJobService>();
builder.Services.AddHostedService(provider => provider.GetRequiredService<ConversionJobService>());
builder.Services.AddSingleton<AuditLogService>();
builder.Services.AddSingleton<RuntimeSettingsService>();
builder.Services.AddSingleton<LocalAdminService>();
builder.Services.AddSingleton<AdminSessionVersionService>();
builder.Services.AddSingleton<LdapConnectionService>();
var authentication = builder.Services.AddAuthentication(LocalAdminAuthenticationScheme);
authentication
    .AddNegotiate()
    .AddCookie(LocalAdminAuthenticationScheme, options =>
    {
        options.Cookie.Name = LocalAdminCookieName;
        options.Cookie.HttpOnly = true;
        options.Cookie.SameSite = SameSiteMode.Strict;
        options.Cookie.SecurePolicy = CookieSecurePolicy.Always;
        options.ExpireTimeSpan = TimeSpan.FromHours(8);
        options.SlidingExpiration = true;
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
        options.ForwardDefaultSelector = context =>
            context.Request.Cookies.ContainsKey(SignedOutCookieName)
                ? LocalAdminAuthenticationScheme
                : context.Request.Cookies.ContainsKey(LocalAdminCookieName)
                ? LocalAdminAuthenticationScheme
                : NegotiateDefaults.AuthenticationScheme;
    });
var runtimeSettingsPath = Path.Combine(dataDirectory, "runtime-settings.json");
var adminGroups = EndpointHelpers.TryReadGroupsFromRuntimeSettings(runtimeSettingsPath, "AdminGroups")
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
            {
                if (context.Resource is not HttpContext httpContext)
                    return false;
                var sessions = httpContext.RequestServices.GetRequiredService<AdminSessionVersionService>();
                return sessions.IsCurrent(context.User)
                    && (context.User.HasClaim("urn:officeconverter:administrator-session", "true")
                        || context.User.HasClaim(LocalAdminService.BreakGlassClaimType, "true"));
            }));
});
builder.Services.Configure<FormOptions>(options =>
{
    options.MultipartBodyLengthLimit = 200 * 1024 * 1024 + 1024 * 1024;
});
builder.WebHost.ConfigureKestrel(options =>
{
    options.Limits.MaxRequestBodySize = 200 * 1024 * 1024 + 1024 * 1024;
});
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

app.MapAuthEndpoints();
app.MapAdminEndpoints();
app.MapConversionEndpoints();

app.Run();
