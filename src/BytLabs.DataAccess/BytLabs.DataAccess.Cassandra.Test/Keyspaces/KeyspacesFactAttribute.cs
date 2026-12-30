namespace BytLabs.DataAccess.Cassandra.Test.Keyspaces;

/// <summary>
/// A test against real Amazon Keyspaces: skipped unless <c>keyspaces.local.json</c> holds a log-in.
/// </summary>
public sealed class KeyspacesFactAttribute : FactAttribute
{
    public KeyspacesFactAttribute()
    {
        if (KeyspacesSettings.TryLoad() == null)
            Skip = "No Keyspaces log-in: copy keyspaces.local.json.example to keyspaces.local.json and fill it in.";
    }
}
