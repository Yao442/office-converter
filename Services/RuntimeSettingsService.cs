using System.Text.Json;
using System.Text.Json.Nodes;
using System.Security.Cryptography;
using System.Text;

namespace OfficeConverter.Services;

public sealed class RuntimeSettingsService
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
    private readonly SemaphoreSlim _lock = new(1, 1);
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

    public async Task SaveAdministratorGroupsAsync(
        string[] adminGroups,
        CancellationToken cancellationToken)
    {
        await UpdateAsync(settings =>
        {
            var authentication = GetOrCreateObject(settings, "Authentication");
            authentication["AdminGroups"] = JsonSerializer.SerializeToNode(adminGroups);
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

    public async Task<bool> HasLdapBindPasswordAsync(CancellationToken cancellationToken)
    {
        await _lock.WaitAsync(cancellationToken);
        try
        {
            var settings = await ReadCurrentSettingsAsync(cancellationToken);
            return settings["Ldap"]?["ProtectedBindPassword"]?.GetValue<string>() is { Length: > 0 };
        }
        finally
        {
            _lock.Release();
        }
    }

    public async Task<string?> GetLdapBindPasswordAsync(CancellationToken cancellationToken)
    {
        await _lock.WaitAsync(cancellationToken);
        try
        {
            var settings = await ReadCurrentSettingsAsync(cancellationToken);
            var protectedValue = settings["Ldap"]?["ProtectedBindPassword"]?.GetValue<string>();
            return string.IsNullOrEmpty(protectedValue) ? null : UnprotectSecret(protectedValue);
        }
        finally
        {
            _lock.Release();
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
        CryptographicOperations.ZeroMemory(protectedBytes);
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
        await _lock.WaitAsync(cancellationToken);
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
            _lock.Release();
        }
    }

    // Reads straight from the persisted file (or its configuration-backed default) on every
    // call, unlike the group settings which are only read once into IConfiguration
    // at startup. That's deliberate: a banner is meant to go up immediately without requiring
    // an admin to restart the whole service just to post a notice.
    public async Task<string> GetBannerMessageAsync(CancellationToken cancellationToken)
    {
        await _lock.WaitAsync(cancellationToken);
        try
        {
            var settings = await ReadCurrentSettingsAsync(cancellationToken);
            return settings["Banner"]?["Message"] is JsonValue value && value.TryGetValue<string>(out var message)
                ? message
                : string.Empty;
        }
        finally
        {
            _lock.Release();
        }
    }

    private async Task UpdateAsync(Action<JsonObject> update, CancellationToken cancellationToken)
    {
        var temporaryPath = _path + ".tmp";
        await _lock.WaitAsync(cancellationToken);
        try
        {
            var settings = await ReadCurrentSettingsAsync(cancellationToken);
            update(settings);
            try
            {
                await File.WriteAllTextAsync(
                    temporaryPath,
                    settings.ToJsonString(JsonOptions),
                    cancellationToken);
                if (File.Exists(_path))
                    File.Replace(temporaryPath, _path, null);
                else
                    File.Move(temporaryPath, _path);
            }
            catch
            {
                try { File.Delete(temporaryPath); } catch { /* best effort */ }
                throw;
            }
        }
        finally
        {
            _lock.Release();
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
            },
            ["Server"] = new JsonObject
            {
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
