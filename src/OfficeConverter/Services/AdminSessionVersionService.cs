namespace OfficeConverter.Services;

/// <summary>
/// Invalidates every issued administrator cookie when security-sensitive
/// authorization or break-glass credentials change. A restart also invalidates
/// existing cookies because a new version is generated for each process.
/// </summary>
public sealed class AdminSessionVersionService
{
    public const string ClaimType = "urn:officeconverter:admin-session-version";

    private string _current = NewVersion();
    private readonly object _sync = new();

    public string Current => Volatile.Read(ref _current);

    public string Capture() => Current;

    public bool TryIssue(string expectedVersion, out string issuedVersion)
    {
        lock (_sync)
        {
            issuedVersion = _current;
            return string.Equals(expectedVersion, _current, StringComparison.Ordinal);
        }
    }

    public bool IsCurrent(System.Security.Claims.ClaimsPrincipal principal) =>
        string.Equals(
            principal.FindFirst(ClaimType)?.Value,
            Current,
            StringComparison.Ordinal);

    public void InvalidateAll()
    {
        lock (_sync)
            Volatile.Write(ref _current, NewVersion());
    }

    private static string NewVersion() => Guid.NewGuid().ToString("N");
}
