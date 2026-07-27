using System.Security.Cryptography;
using System.Text.Json;

namespace OfficeConverter.Services;

/// <summary>
/// A break-glass local administrator account, entirely separate from the normal Windows/AD
/// authorization model. It exists only so the admin console stays reachable if Negotiate
/// auth or AD group membership is ever misconfigured - it is not meant as a day-to-day
/// login path. On first run (when no credential file exists yet) a strong random password
/// is generated, hashed, and the plaintext is shown exactly once; nothing after that point
/// can recover it, only overwrite it via <see cref="ChangePasswordAsync"/>.
/// </summary>
public sealed class LocalAdminService
{
    public const string BreakGlassClaimType = "urn:officeconverter:breakglass-admin";

    private const int GeneratedPasswordLength = 24;
    private const string PasswordAlphabet =
        "ABCDEFGHJKLMNPQRSTUVWXYZabcdefghijkmnopqrstuvwxyz23456789!@#$%^&*-_";

    private readonly SemaphoreSlim _lock = new(1, 1);
    private readonly string _credentialsPath;
    private readonly string _initialPasswordPath;
    private readonly ILogger<LocalAdminService> _logger;
    private readonly AdminSessionVersionService _adminSessions;

    public LocalAdminService(
        IConfiguration configuration,
        IHostEnvironment environment,
        ILogger<LocalAdminService> logger,
        AdminSessionVersionService adminSessions)
    {
        _logger = logger;
        _adminSessions = adminSessions;
        Username = configuration["LocalAdmin:Username"] is { Length: > 0 } configured
            ? configured
            : "breakglass-admin";

        var configuredDirectory = configuration["Server:DataDirectory"] ?? "data";
        var dataDirectory = Path.IsPathRooted(configuredDirectory)
            ? configuredDirectory
            : Path.Combine(environment.ContentRootPath, configuredDirectory);
        Directory.CreateDirectory(dataDirectory);
        _credentialsPath = Path.Combine(dataDirectory, "local-admin.json");
        _initialPasswordPath = Path.Combine(dataDirectory, "local-admin-initial-password.txt");
    }

    public string Username { get; }

    /// <summary>Generates and persists a random password the first time the app ever runs. A no-op on every later start.</summary>
    public async Task EnsureProvisionedAsync(CancellationToken cancellationToken)
    {
        await _lock.WaitAsync(cancellationToken);
        try
        {
            if (File.Exists(_credentialsPath))
                return;

            var password = GenerateRandomPassword();
            var notice =
                $"""
                Office Converter break-glass administrator account
                ====================================================
                Username: {Username}
                Password: {password}

                This is the only plaintext copy of the initial password. The data
                directory is restricted to administrators and the application identity.
                Sign in from the admin console, change the password immediately, and
                then delete this file.

                Generated: {DateTimeOffset.UtcNow:u}
                """;
            await File.WriteAllTextAsync(_initialPasswordPath, notice, cancellationToken);
            try
            {
                await WriteCredentialAsync(PasswordHashing.Hash(password), cancellationToken);
            }
            catch
            {
                try { File.Delete(_initialPasswordPath); } catch { /* Preserve the provisioning failure. */ }
                throw;
            }

            _logger.LogWarning(
                "Break-glass administrator account created (username: {Username}). " +
                "One-time password written to {Path} - read it now, then delete the file.",
                Username, _initialPasswordPath);
        }
        finally
        {
            _lock.Release();
        }
    }

    public async Task<bool> VerifyPasswordAsync(string username, string password, CancellationToken cancellationToken)
    {
        await _lock.WaitAsync(cancellationToken);
        StoredCredential? credential;
        try
        {
            credential = await ReadCredentialAsync(cancellationToken);
        }
        finally
        {
            _lock.Release();
        }

        // Always hash something so a wrong username doesn't return measurably faster
        // than a wrong password and leak which one was correct via response timing.
        var hashToCheck = credential?.PasswordHash ?? DecoyHash;
        var verified = PasswordHashing.Verify(password, hashToCheck);
        return verified && credential is not null && string.Equals(username, Username, StringComparison.Ordinal);
    }

    public async Task ChangePasswordAsync(string newPassword, CancellationToken cancellationToken)
    {
        await _lock.WaitAsync(cancellationToken);
        try
        {
            await WriteCredentialAsync(PasswordHashing.Hash(newPassword), cancellationToken);
            _adminSessions.InvalidateAll();
            // The one-time file is meaningless once a real password has been set.
            try { File.Delete(_initialPasswordPath); } catch { /* best effort */ }
        }
        finally
        {
            _lock.Release();
        }
    }

    private static readonly string DecoyHash = PasswordHashing.Hash(Convert.ToBase64String(RandomNumberGenerator.GetBytes(24)));

    private async Task WriteCredentialAsync(string passwordHash, CancellationToken cancellationToken)
    {
        var temporaryPath = _credentialsPath + ".tmp";
        try
        {
            await File.WriteAllTextAsync(
                temporaryPath,
                JsonSerializer.Serialize(new StoredCredential(passwordHash)),
                cancellationToken);
            if (File.Exists(_credentialsPath))
                File.Replace(temporaryPath, _credentialsPath, null);
            else
                File.Move(temporaryPath, _credentialsPath);
        }
        catch
        {
            try { File.Delete(temporaryPath); } catch { /* best effort */ }
            throw;
        }
    }

    private async Task<StoredCredential?> ReadCredentialAsync(CancellationToken cancellationToken)
    {
        if (!File.Exists(_credentialsPath))
            return null;
        var json = await File.ReadAllTextAsync(_credentialsPath, cancellationToken);
        return JsonSerializer.Deserialize<StoredCredential>(json);
    }

    private static string GenerateRandomPassword()
    {
        Span<char> buffer = stackalloc char[GeneratedPasswordLength];
        for (var i = 0; i < buffer.Length; i++)
            buffer[i] = PasswordAlphabet[RandomNumberGenerator.GetInt32(PasswordAlphabet.Length)];
        return new string(buffer);
    }

    private sealed record StoredCredential(string PasswordHash);
}
