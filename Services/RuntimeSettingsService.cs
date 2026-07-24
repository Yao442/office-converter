using System.Text.Json;
using System.Text.Json.Nodes;
using System.Security.Cryptography;
using System.Text;

namespace OfficeConverter.Services;

public sealed class RuntimeSettingsService
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private readonly string _path;
    private readonly IConfiguration _configuration;

    public RuntimeSettingsService(IHostEnvironment environment, IConfiguration configuration)
    {
        _configuration = configuration;
        var configuredDirectory = configuration["Server:DataDirectory"] ?? "data";
        var dataDirectory = Path.IsPathRooted(configuredDirectory)
            ? configuredDirectory
            : Path.Combine(environment.ContentRootPath, configuredDirectory);
        Directory.CreateDirectory(dataDirectory);
        _path = Path.Combine(dataDirectory, "runtime-settings.json");
    }

    public async Task SaveServerCertificateAsync(
        string thumbprint,
        bool redirectToHttps,
        CancellationToken cancellationToken)
    {
        await UpdateAsync(settings =>
        {
            var server = GetOrCreateObject(settings, "Server");
            server["CertificateThumbprint"] = thumbprint;
            server["RedirectToHttps"] = redirectToHttps;
        }, cancellationToken);
    }

    public async Task SaveGroupsAsync(
        string[] adminGroups,
        string[] userGroups,
        CancellationToken cancellationToken)
    {
        await UpdateAsync(settings =>
        {
            var authentication = GetOrCreateObject(settings, "Authentication");
            authentication["AdminGroups"] = JsonSerializer.SerializeToNode(adminGroups);
            authentication["UserGroups"] = JsonSerializer.SerializeToNode(userGroups);
        }, cancellationToken);
    }

    public async Task SaveBannerMessageAsync(string message, CancellationToken cancellationToken)
    {
        await UpdateAsync(settings =>
        {
            var banner = GetOrCreateObject(settings, "Banner");
            banner["Message"] = message;
        }, cancellationToken);
    }

    public async Task SaveLdapSettingsAsync(
        DirectoryLdapSettings value,
        string? bindPassword,
        CancellationToken cancellationToken)
    {
        await UpdateAsync(settings =>
        {
            var ldap = GetOrCreateObject(settings, "Ldap");
            ldap["Enabled"] = value.Enabled;
            ldap["Host"] = value.Host;
            ldap["Port"] = value.Port;
            ldap["UseSsl"] = value.UseSsl;
            ldap["BaseDn"] = value.BaseDn;
            ldap["BindUsername"] = value.BindUsername;
            if (value.BindUsername.Length == 0)
                ldap.Remove("ProtectedBindPassword");
            else if (!string.IsNullOrEmpty(bindPassword))
                ldap["ProtectedBindPassword"] = ProtectSecret(bindPassword);
        }, cancellationToken);
    }

    public async Task<bool> HasLdapBindPasswordAsync(CancellationToken cancellationToken) =>
        await ReadLdapSecretAsync(decrypt: false, cancellationToken) is not null;

    public async Task<string?> GetLdapBindPasswordAsync(CancellationToken cancellationToken) =>
        await ReadLdapSecretAsync(decrypt: true, cancellationToken);

    private async Task<string?> ReadLdapSecretAsync(bool decrypt, CancellationToken cancellationToken)
    {
        await _writeLock.WaitAsync(cancellationToken);
        try
        {
            var settings = await ReadCurrentSettingsAsync(cancellationToken);
            var protectedValue = settings["Ldap"]?["ProtectedBindPassword"]?.GetValue<string>();
            if (string.IsNullOrEmpty(protectedValue))
                return null;
            return decrypt ? UnprotectSecret(protectedValue) : string.Empty;
        }
        finally
        {
            _writeLock.Release();
        }
    }

    private static string ProtectSecret(string value)
    {
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("LDAP password persistence requires Windows DPAPI.");
        var clearBytes = Encoding.UTF8.GetBytes(value);
        try
        {
            return Convert.ToBase64String(ProtectedData.Protect(
                clearBytes,
                Encoding.UTF8.GetBytes("OfficeConverter.LdapBindPassword.v1"),
                DataProtectionScope.CurrentUser));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(clearBytes);
        }
    }

    private static string UnprotectSecret(string value)
    {
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("LDAP password persistence requires Windows DPAPI.");
        var protectedBytes = Convert.FromBase64String(value);
        var clearBytes = ProtectedData.Unprotect(
            protectedBytes,
            Encoding.UTF8.GetBytes("OfficeConverter.LdapBindPassword.v1"),
            DataProtectionScope.CurrentUser);
        try
        {
            return Encoding.UTF8.GetString(clearBytes);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(clearBytes);
        }
    }

    public async Task<DirectoryLdapSettings> GetLdapSettingsAsync(CancellationToken cancellationToken)
    {
        await _writeLock.WaitAsync(cancellationToken);
        try
        {
            var settings = await ReadCurrentSettingsAsync(cancellationToken);
            var ldap = settings["Ldap"];
            return new DirectoryLdapSettings(
                ldap?["Enabled"]?.GetValue<bool>() ?? false,
                ldap?["Host"]?.GetValue<string>() ?? string.Empty,
                ldap?["Port"]?.GetValue<int>() ?? 636,
                ldap?["UseSsl"]?.GetValue<bool>() ?? true,
                ldap?["BaseDn"]?.GetValue<string>() ?? string.Empty,
                ldap?["BindUsername"]?.GetValue<string>() ?? string.Empty);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    // Reads straight from the persisted file (or its configuration-backed default) on every
    // call, unlike the group/certificate settings which are only read once into IConfiguration
    // at startup. That's deliberate: a banner is meant to go up immediately without requiring
    // an admin to restart the whole service just to post a notice.
    public async Task<string> GetBannerMessageAsync(CancellationToken cancellationToken)
    {
        await _writeLock.WaitAsync(cancellationToken);
        try
        {
            var settings = await ReadCurrentSettingsAsync(cancellationToken);
            return settings["Banner"]?["Message"] is JsonValue value && value.TryGetValue<string>(out var message)
                ? message
                : string.Empty;
        }
        finally
        {
            _writeLock.Release();
        }
    }

    private async Task UpdateAsync(Action<JsonObject> update, CancellationToken cancellationToken)
    {
        var temporaryPath = _path + ".tmp";
        await _writeLock.WaitAsync(cancellationToken);
        try
        {
            var settings = await ReadCurrentSettingsAsync(cancellationToken);
            update(settings);
            await File.WriteAllTextAsync(
                temporaryPath,
                settings.ToJsonString(JsonOptions),
                cancellationToken);
            File.Move(temporaryPath, _path, overwrite: true);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    private async Task<JsonObject> ReadCurrentSettingsAsync(CancellationToken cancellationToken)
    {
        if (File.Exists(_path))
        {
            var json = await File.ReadAllTextAsync(_path, cancellationToken);
            if (JsonNode.Parse(json) is JsonObject persisted)
                return persisted;
        }

        return new JsonObject
        {
            ["Authentication"] = new JsonObject
            {
                ["AdminGroups"] = JsonSerializer.SerializeToNode(
                    _configuration.GetSection("Authentication:AdminGroups").Get<string[]>() ?? []),
                ["UserGroups"] = JsonSerializer.SerializeToNode(
                    _configuration.GetSection("Authentication:UserGroups").Get<string[]>() ?? []),
            },
            ["Server"] = new JsonObject
            {
                ["HttpPort"] = _configuration.GetValue("Server:HttpPort", 5000),
                ["HttpsPort"] = _configuration.GetValue("Server:HttpsPort", 5443),
                ["CertificateThumbprint"] = _configuration["Server:CertificateThumbprint"],
                ["RedirectToHttps"] = _configuration.GetValue("Server:RedirectToHttps", false),
                ["DataDirectory"] = _configuration["Server:DataDirectory"] ?? "data",
            },
            ["Banner"] = new JsonObject
            {
                ["Message"] = _configuration["Banner:Message"] ?? string.Empty,
            },
        };
    }

    private static JsonObject GetOrCreateObject(JsonObject parent, string propertyName)
    {
        if (parent[propertyName] is JsonObject existing)
            return existing;

        var created = new JsonObject();
        parent[propertyName] = created;
        return created;
    }
}
