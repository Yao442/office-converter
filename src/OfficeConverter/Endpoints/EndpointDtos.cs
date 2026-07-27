namespace OfficeConverter;

public static class AuthConstants
{
    public const string LocalAdminAuthenticationScheme = "LocalAdmin";
    public const string AdaptiveAuthenticationScheme = "AdaptiveAuthentication";
    public const string LocalAdminCookieName = "oc_local_admin";
    public const string SignedOutCookieName = "oc_signed_out";
}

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
