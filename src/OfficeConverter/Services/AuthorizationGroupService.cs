namespace OfficeConverter.Services;

/// <summary>
/// Holds the authorization groups used by the live policies. Updates replace both
/// immutable array snapshots atomically so requests never observe a partially applied
/// administrator/user configuration.
/// </summary>
public sealed class AuthorizationGroupService
{
    private GroupSnapshot _snapshot;

    public AuthorizationGroupService(string[] administratorGroups)
    {
        _snapshot = new GroupSnapshot(administratorGroups.ToArray());
    }

    public string[] AdministratorGroups => Volatile.Read(ref _snapshot).AdministratorGroups.ToArray();
    public void Update(string[] administratorGroups) =>
        Volatile.Write(ref _snapshot, new GroupSnapshot(administratorGroups.ToArray()));

    private sealed record GroupSnapshot(string[] AdministratorGroups);
}
