namespace OfficeConverter.Services;

/// <summary>
/// Holds the authorization groups used by the live policies. Updates replace both
/// immutable array snapshots atomically so requests never observe a partially applied
/// administrator/user configuration.
/// </summary>
public sealed class AuthorizationGroupService
{
    private GroupSnapshot _snapshot;

    public AuthorizationGroupService(string[] administratorGroups, string[] userGroups)
    {
        _snapshot = new GroupSnapshot(administratorGroups, userGroups);
    }

    public string[] AdministratorGroups => Volatile.Read(ref _snapshot).AdministratorGroups;
    public string[] UserGroups => Volatile.Read(ref _snapshot).UserGroups;

    public void Update(string[] administratorGroups, string[] userGroups) =>
        Volatile.Write(ref _snapshot, new GroupSnapshot(administratorGroups, userGroups));

    private sealed record GroupSnapshot(string[] AdministratorGroups, string[] UserGroups);
}
