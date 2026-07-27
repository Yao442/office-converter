using System.Net;

namespace OfficeConverter;

public static class EndpointHelpers
{
    internal static bool IsSafeAdminMutation(HttpRequest request)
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

    internal static string[] NormalizeGroups(string[]? groups) =>
        (groups ?? [])
            .Select(group => group.Trim())
            .Where(group => group.Length is > 0 and <= 256 && !group.Any(char.IsControl))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(50)
            .ToArray();

    internal static string NormalizeBannerMessage(string? message) =>
        new((message ?? string.Empty).Trim().Where(c => !char.IsControl(c) || c is '\n' or '\t').ToArray());

    internal static string SanitizeForAudit(string value) =>
        new(value.Where(c => !char.IsControl(c)).Take(256).ToArray());

    internal static bool IsReservedWindowsFileName(string fileName)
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

    internal static string[]? TryReadGroupsFromRuntimeSettings(string runtimeSettingsPath, string propertyName)
    {
        if (!File.Exists(runtimeSettingsPath))
            return null;
        try
        {
            using var document = System.Text.Json.JsonDocument.Parse(File.ReadAllText(runtimeSettingsPath));
            if (document.RootElement.TryGetProperty("Authentication", out var authentication)
                && authentication.TryGetProperty(propertyName, out var groups)
                && groups.ValueKind == System.Text.Json.JsonValueKind.Array)
            {
                return groups.EnumerateArray()
                    .Select(element => element.GetString())
                    .Where(value => value is not null)
                    .Select(value => value!)
                    .ToArray();
            }
        }
        catch (System.Text.Json.JsonException)
        {
            // Fall back to the appsettings.json default below.
        }
        return null;
    }

    internal static (bool Resolved, string? SecurityIdentifier, string? Error) ResolveWindowsAccount(string accountName)
    {
        if (!OperatingSystem.IsWindows())
            return (false, null, "AD account resolution is available only on Windows.");

        try
        {
            var account = new System.Security.Principal.NTAccount(accountName);
            var sid = (System.Security.Principal.SecurityIdentifier)account.Translate(typeof(System.Security.Principal.SecurityIdentifier));
            return (true, sid.Value, null);
        }
        catch (System.Security.Principal.IdentityNotMappedException)
        {
            return (false, null, "The group could not be resolved by Windows.");
        }
        catch (SystemException)
        {
            return (false, null, "The domain controller or local security authority was unavailable.");
        }
    }

    internal static (OfficeConverter.Services.DirectoryLdapSettings? Settings, string? Error) ValidateLdapSettings(LdapSettingsUpdate update)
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
        return (new OfficeConverter.Services.DirectoryLdapSettings(update.Enabled, host, port, update.UseSsl, baseDn, bindUsername), null);
    }

    internal static async Task<UploadedFile> CopyUploadAsync(
        Stream source,
        string destination,
        long existingBatchBytes,
        long maximumFileBytes,
        long maximumBatchBytes,
        CancellationToken cancellationToken)
    {
        var buffer = System.Buffers.ArrayPool<byte>.Shared.Rent(64 * 1024);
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
            System.Buffers.ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    internal static string GetPublicConversionOwner(HttpContext context, bool createSession)
    {
        const string PublicConversionCookieName = "oc_conversion_session";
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
                Secure = true,
                MaxAge = TimeSpan.FromHours(8),
                IsEssential = true,
            });
        return session;
    }
}
