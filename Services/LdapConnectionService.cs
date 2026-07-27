using System.DirectoryServices.Protocols;
using System.Net;

namespace OfficeConverter.Services;

public sealed record DirectoryLdapSettings(
    bool Enabled,
    string Host,
    int Port,
    bool UseSsl,
    string BaseDn,
    string BindUsername);

public sealed record LdapTestResult(
    bool Success,
    string? Error,
    string Host,
    int Port,
    bool UseSsl,
    string BaseDn,
    string Authentication);

public sealed class LdapConnectionService
{
    public async Task<LdapTestResult> TestAsync(
        DirectoryLdapSettings settings,
        string? password,
        CancellationToken cancellationToken)
    {
        return await Task.Run(() => Test(settings, password), cancellationToken);
    }

    private static LdapTestResult Test(DirectoryLdapSettings settings, string? password)
    {
        var authentication = string.IsNullOrWhiteSpace(settings.BindUsername)
            ? "Windows integrated"
            : "Explicit bind";
        try
        {
            var identifier = new LdapDirectoryIdentifier(settings.Host, settings.Port);
            using var connection = new LdapConnection(identifier)
            {
                AuthType = string.IsNullOrWhiteSpace(settings.BindUsername)
                    ? AuthType.Negotiate
                    : AuthType.Basic,
                Timeout = TimeSpan.FromSeconds(10),
            };
            connection.SessionOptions.ProtocolVersion = 3;
            connection.SessionOptions.SecureSocketLayer = settings.UseSsl;
            if (string.IsNullOrWhiteSpace(settings.BindUsername))
            {
                // Supplying the default credential explicitly is important for a server
                // process. Leaving Credential unset can cause SSPI to attempt interactive
                // credential acquisition (including a Windows Smart Card dialog) when the
                // host's policy enables certificate-based authentication.
                connection.Credential = CredentialCache.DefaultNetworkCredentials;
                if (!settings.UseSsl)
                {
                    connection.SessionOptions.Signing = true;
                    connection.SessionOptions.Sealing = true;
                }
            }
            else
            {
                connection.Credential = new NetworkCredential(settings.BindUsername, password ?? string.Empty);
            }

            connection.Bind();
            var request = new SearchRequest(
                settings.BaseDn,
                "(objectClass=*)",
                SearchScope.Base,
                "distinguishedName");
            _ = (SearchResponse)connection.SendRequest(request, TimeSpan.FromSeconds(10));
            return new(true, null, settings.Host, settings.Port, settings.UseSsl, settings.BaseDn, authentication);
        }
        catch (Exception ex) when (ex is
            LdapException or
            DirectoryOperationException or
            InvalidOperationException or
            System.Net.Sockets.SocketException or
            System.Security.Authentication.AuthenticationException)
        {
            return new(false, ex.Message, settings.Host, settings.Port, settings.UseSsl, settings.BaseDn, authentication);
        }
    }
}
