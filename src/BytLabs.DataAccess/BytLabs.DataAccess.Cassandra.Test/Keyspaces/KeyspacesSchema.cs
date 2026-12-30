using System.Diagnostics;
using Cassandra;

namespace BytLabs.DataAccess.Cassandra.Test.Keyspaces;

/// <summary>Schema statements of the Keyspaces checks' own fixtures, and the cleanup they share.</summary>
public static class KeyspacesSchema
{
    /// <summary>
    /// Sends a schema statement. Refused as one too many at once, it is sent again after 2 s until
    /// <see cref="KeyspacesCheckFixture.SchemaLimit"/>; any other error surfaces at once, unless
    /// <paramref name="retryAnyError"/>.
    /// </summary>
    public static async Task SendAsync(ISession session, string cql, bool retryAnyError = false, Action? onTooManyAtOnce = null)
    {
        var watch = Stopwatch.StartNew();
        while (true)
        {
            try
            {
                await session.ExecuteAsync(new SimpleStatement(cql).SetIdempotence(true));
                return;
            }
            catch (DriverException e) when (watch.Elapsed < KeyspacesCheckFixture.SchemaLimit && (retryAnyError || IsTooManyAtOnce(e)))
            {
                if (IsTooManyAtOnce(e))
                    onTooManyAtOnce?.Invoke();
                await Task.Delay(TimeSpan.FromSeconds(2));
            }
        }
    }

    public static async Task<bool> KeyspaceExistsAsync(ISession session, string keyspace)
    {
        var rows = await session.ExecuteAsync(new SimpleStatement(
            "SELECT keyspace_name FROM system_schema_mcs.keyspaces WHERE keyspace_name = ?", keyspace).SetIdempotence(true));
        return rows.Any();
    }

    /// <summary>Drops the keyspace and waits until it is gone.</summary>
    public static async Task DropKeyspaceAsync(ISession session, string keyspace, Action? onTooManyAtOnce = null)
    {
        // Tried again on any driver error: a table still being created can hold the drop up.
        await SendAsync(session, $"DROP KEYSPACE IF EXISTS {keyspace}", retryAnyError: true, onTooManyAtOnce);
        await KeyspacesCheckFixture.WaitAsync(() => KeyspaceExistsAsync(session, keyspace), exists => !exists,
            KeyspacesCheckFixture.SchemaLimit, _ => $"keyspace {keyspace} to be gone (check it by hand)");
    }

    /// <summary>
    /// Runs a check and then its cleanup, whatever the check did. When both fail, the error says so for both: the
    /// check's own error is the cause, and the cleanup's is in the message. Not masked.
    /// </summary>
    public static async Task WithCleanupAsync(Func<Task> check, Func<Task> cleanup)
    {
        try
        {
            await check();
        }
        catch (Exception failure)
        {
            try
            {
                await cleanup();
            }
            catch (Exception left)
            {
                throw new InvalidOperationException(
                    $"The check failed (see the cause), and so did its cleanup (check it by hand): {KeyspacesRedaction.Describe(left)}", failure);
            }

            throw;
        }

        await cleanup();
    }

    private static bool IsTooManyAtOnce(DriverException e)
        => e is InvalidQueryException && e.Message.Contains("Too many concurrent requests", StringComparison.OrdinalIgnoreCase);
}
