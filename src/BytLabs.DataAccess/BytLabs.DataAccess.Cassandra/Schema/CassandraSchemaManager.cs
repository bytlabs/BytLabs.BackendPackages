using System.Runtime.ExceptionServices;
using BytLabs.DataAccess.Cassandra.Configuration;
using BytLabs.DataAccess.Cassandra.Session;
using BytLabs.DataAccess.Cassandra.Tenancy;
using BytLabs.Infrastructure.Exceptions;
using Cassandra;
using GuardClauses;

namespace BytLabs.DataAccess.Cassandra.Schema;

/// <summary>
/// Creates a tenant's keyspace and every registered time-series table in it, and adds the columns an
/// existing table does not have yet.
/// </summary>
/// <remarks>
/// Use <see cref="EnsureTenantSchemaAsync"/> when onboarding a tenant, or <see cref="GenerateCql"/>
/// to apply the same DDL out of band in production. <see cref="ClearTenantAsync"/> empties a tenant's tables;
/// removing the keyspace itself is <c>DROP KEYSPACE</c>, and there is deliberately no API for that.
/// <see cref="GenerateCql"/> only creates: it gives no <c>ALTER TABLE</c> for the columns a type has gained,
/// and on Keyspaces it does not switch TTL on for a table that already exists without it.
/// Everything but <see cref="GenerateCql"/> waits up to <c>Schema.ConnectionWait</c> for the source's connection; when
/// connecting fails, it throws at once.
/// </remarks>
public interface ICassandraSchemaManager
{
    /// <summary>The DDL for one tenant: keyspace, then every table; <c>;\n</c>-separated.</summary>
    string GenerateCql(string tenantId);

    /// <summary>
    /// Creates the tenant's keyspace and tables if missing, and adds missing value columns to existing
    /// tables (on Keyspaces, waits until ACTIVE). A column the point type no longer has is left alone.
    /// </summary>
    /// <exception cref="InfrastructureException">A column has another type than the point's property, or the
    /// table's primary key has a column more or less than the type's: neither can be changed, so the table is
    /// left as it is.</exception>
    Task EnsureTenantSchemaAsync(string tenantId, CancellationToken ct);

    /// <summary>Runs <see cref="EnsureTenantSchemaAsync"/> for every configured tenant.</summary>
    Task EnsureAllTenantsAsync(CancellationToken ct);

    /// <summary>
    /// Deletes every row of every registered table of one tenant. <b>This cannot be undone.</b> Other tenants,
    /// and tables not registered on this source, are left alone.
    /// </summary>
    /// <remarks>
    /// Creates the schema first where it is missing, as <see cref="EnsureTenantSchemaAsync"/> does. Pass only ids you
    /// know: with <c>AllowUnlistedTenants</c> a mistyped id makes a new, empty keyspace. Apache Cassandra
    /// truncates each table. Amazon Keyspaces has no truncate: each table is dropped and created again as this
    /// source defines it, so settings changed by hand on it (capacity mode, point-in-time recovery, tags) and columns
    /// the point type no longer has are lost, and reads and writes of the tenant fail until it is back. Stop the
    /// tenant's writes first: a row written while this runs may or may not survive. <paramref name="ct"/> is
    /// honoured between tables only: once a table's drop is sent, the call goes on until that table is back, for at
    /// most <c>ActivePollTimeout</c> per step. When it fails or is cancelled, some tables may already be empty, and
    /// after a failure one may be missing. Calling it again, or <see cref="EnsureTenantSchemaAsync"/>, puts that
    /// right; after a failure, wait a moment first, since a drop may still be under way.
    /// </remarks>
    /// <exception cref="InfrastructureException">The tenant may not use this source (nothing is deleted), or as for
    /// <see cref="EnsureTenantSchemaAsync"/>.</exception>
    Task ClearTenantAsync(string tenantId, CancellationToken ct);
}

/// <summary>
/// Default <see cref="ICassandraSchemaManager"/>.
/// </summary>
public sealed class CassandraSchemaManager : ICassandraSchemaManager
{
    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan ColumnLookLimit = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan ColumnLookDelay = TimeSpan.FromSeconds(1);

    // Keyspaces refuses schema statements sent at once, so the source sends them one at a time.
    private readonly SemaphoreSlim _schemaGate = new(1, 1);

    private readonly CassandraDatabaseConfiguration _config;
    private readonly CassandraKeyspaceResolver _keyspaces;
    private readonly CassandraSessionFactory _sessions;
    private readonly IReadOnlyList<ITimeSeriesTableDefinition> _tables;

    /// <summary>Initializes the manager.</summary>
    public CassandraSchemaManager(
        CassandraDatabaseConfiguration config,
        CassandraKeyspaceResolver keyspaces,
        CassandraSessionFactory sessions,
        IEnumerable<ITimeSeriesTableDefinition> tables)
    {
        GuardClause.ArgumentIsNotNull(config, nameof(config));
        GuardClause.ArgumentIsNotNull(keyspaces, nameof(keyspaces));
        GuardClause.ArgumentIsNotNull(sessions, nameof(sessions));
        GuardClause.ArgumentIsNotNull(tables, nameof(tables));
        _config = config;
        _keyspaces = keyspaces;
        _sessions = sessions;
        _tables = tables.ToList();
    }

    /// <inheritdoc />
    public string GenerateCql(string tenantId)
    {
        var keyspace = _keyspaces.ResolveFor(tenantId);
        return string.Join(";\n", new[] { KeyspaceCql(keyspace) }.Concat(_tables.Select(t => t.CreateTableCql(keyspace, _config.Flavor)))) + ";\n";
    }

    /// <inheritdoc />
    public async Task EnsureTenantSchemaAsync(string tenantId, CancellationToken ct)
    {
        var keyspace = _keyspaces.ResolveFor(tenantId);
        await EnsureSchemaAsync(await _sessions.GetSessionForSchemaAsync(ct), keyspace, ct);
    }

    /// <inheritdoc />
    public async Task ClearTenantAsync(string tenantId, CancellationToken ct)
    {
        var keyspace = _keyspaces.ResolveFor(tenantId);
        var session = await _sessions.GetSessionForSchemaAsync(ct);
        await EnsureSchemaAsync(session, keyspace, ct);

        // Two point types can share a table.
        foreach (var sameTable in _tables.GroupBy(t => t.Table, StringComparer.Ordinal))
        {
            ct.ThrowIfCancellationRequested();
            if (_config.Flavor != CassandraFlavor.Keyspaces)
            {
                await SchemaAsync(session, $"TRUNCATE TABLE {keyspace}.{sameTable.Key}", ct);
                continue;
            }

            await RecreateTableAsync(session, keyspace, sameTable.First(), ct);
            // Part of making the table again, so not cancelled either.
            foreach (var other in sameTable.Skip(1))
                await AddMissingColumnsAsync(session, keyspace, other, CancellationToken.None);
        }
    }

    private async Task EnsureSchemaAsync(ISession session, string keyspace, CancellationToken ct)
    {
        await SchemaAsync(session, KeyspaceCql(keyspace), ct);
        if (_config.Flavor == CassandraFlavor.Keyspaces)
            await WaitForKeyspaceAsync(session, keyspace, ct);

        foreach (var table in _tables)
        {
            ct.ThrowIfCancellationRequested();
            await CreateTableAsync(session, keyspace, table, ct);
            await AddMissingColumnsAsync(session, keyspace, table, ct);
        }
    }

    /// <inheritdoc />
    public async Task EnsureAllTenantsAsync(CancellationToken ct)
    {
        foreach (var tenantId in _keyspaces.All().Keys)
            await EnsureTenantSchemaAsync(tenantId, ct);
    }

    private string KeyspaceCql(string keyspace) => _config.Flavor == CassandraFlavor.Keyspaces
        ? $"CREATE KEYSPACE IF NOT EXISTS {keyspace} WITH replication = {{'class':'SingleRegionStrategy'}}"
        : $"CREATE KEYSPACE IF NOT EXISTS {keyspace} WITH replication = {{'class':'SimpleStrategy','replication_factor':{_config.Schema.ReplicationFactor}}}";

    private async Task CreateTableAsync(ISession session, string keyspace, ITimeSeriesTableDefinition table, CancellationToken ct)
    {
        Task CreateAsync() => SchemaAsync(session, table.CreateTableCql(keyspace, _config.Flavor), ct);

        // Apache Cassandra has nothing to wait for.
        if (_config.Flavor != CassandraFlavor.Keyspaces)
        {
            await CreateAsync();
            return;
        }

        await CreateUntilActiveAsync(() => ReadTableStatusAsync(session, keyspace, table.Table, ct), CreateAsync,
            $"{keyspace}.{table.Table}", _config.Schema.ActivePollTimeout, PollInterval, ct);
    }

    /// <summary>
    /// Creates an Amazon Keyspaces table and waits until it is ACTIVE. One that is still being dropped, as after a
    /// <see cref="ClearTenantAsync"/> that stopped halfway, is waited out first; one that goes missing while it is
    /// waited for is created again (see <see cref="WaitUntilActiveAsync"/>).
    /// </summary>
    /// <param name="readStatus">The table's status, <c>null</c> when it is not listed.</param>
    /// <param name="create">Sends <c>CREATE TABLE IF NOT EXISTS</c>.</param>
    /// <param name="table">The table, for the error messages.</param>
    /// <param name="limit">How long each of the two waits may take.</param>
    /// <param name="pollInterval">The pause between looks.</param>
    /// <param name="ct">Cancels the waits.</param>
    internal static async Task CreateUntilActiveAsync(Func<Task<string?>> readStatus, Func<Task> create, string table,
        TimeSpan limit, TimeSpan pollInterval, CancellationToken ct)
    {
        await WaitAsync(async () =>
        {
            var status = await readStatus();
            return (!Is(status, "DELETING"), status!);
        }, $"Amazon Keyspaces table {table} was not dropped", limit, pollInterval, ct);

        await create();
        await WaitUntilActiveAsync(readStatus, create, table, limit, pollInterval, ct);
    }

    /// <summary>
    /// Waits until a table whose <c>CREATE</c> was taken is ACTIVE, sending it again while the table is gone. Sent
    /// again, it can be refused because the table is on its way after all, so a refusal is not judged by its text:
    /// it surfaces only when the table is still gone at the time limit. A status read without an answer says neither
    /// "gone" nor "ACTIVE".
    /// </summary>
    private static async Task WaitUntilActiveAsync(Func<Task<string?>> readStatus, Func<Task> create, string table,
        TimeSpan limit, TimeSpan pollInterval, CancellationToken ct)
    {
        var deadline = DateTimeOffset.UtcNow + limit;
        InvalidQueryException? refused = null;
        Exception? unanswered = null;
        var last = "not read";
        while (true)
        {
            var isGone = false;
            try
            {
                var status = await readStatus();
                if (IsActive(status))
                    return;
                isGone = IsGone(status);
                last = status ?? "missing";
            }
            catch (Exception e) when (IsUnanswered(e))
            {
                unanswered = e;
            }

            if (DateTimeOffset.UtcNow >= deadline)
            {
                if (isGone && refused != null)
                    ExceptionDispatchInfo.Throw(refused);
                throw new InfrastructureException(
                    $"Amazon Keyspaces table {table} did not become ACTIVE within {limit} (last status: {last}).", unanswered!);
            }

            if (isGone)
            {
                try
                {
                    await create();
                }
                catch (InvalidQueryException e)
                {
                    refused = e;
                }
            }

            await Task.Delay(pollInterval, ct);
        }
    }

    // Amazon Keyspaces has no TRUNCATE. The gate is held from the drop to the create, so that no other schema
    // statement of this source comes between them; nothing called while it is held may take it again.
    // The token ends the wait for the gate only. A drop that was sent goes on at the server, and the table can
    // still be listed as ACTIVE for a moment, so stopping there would let the next call take it for a ready one.
    internal async Task RecreateTableAsync(ISession session, string keyspace, ITimeSeriesTableDefinition table, CancellationToken ct)
    {
        var name = $"{keyspace}.{table.Table}";
        var create = table.CreateTableCql(keyspace, _config.Flavor);
        var none = CancellationToken.None;
        Task<string?> ReadStatusAsync() => ReadTableStatusAsync(session, keyspace, table.Table, none);

        await _schemaGate.WaitAsync(ct);
        try
        {
            ct.ThrowIfCancellationRequested();
            await SendAsync(session, $"DROP TABLE IF EXISTS {name}", none);
            await WaitAsync(async () =>
            {
                var status = await ReadStatusAsync();
                return (IsGone(status), status!);
            }, $"Amazon Keyspaces table {name} was not dropped", none);
            await SendAsync(session, create, none);
        }
        finally
        {
            _schemaGate.Release();
        }

        await WaitUntilActiveAsync(ReadStatusAsync, () => SchemaAsync(session, create, none), name,
            _config.Schema.ActivePollTimeout, PollInterval, none);
    }

    /// <summary>
    /// Sends a schema change. Refused as one too many at once, it is sent again after
    /// <paramref name="retryDelay"/> until <paramref name="limit"/> has passed; any other error surfaces at once.
    /// </summary>
    internal static async Task SendSchemaAsync(Func<Task> send, TimeSpan limit, TimeSpan retryDelay, CancellationToken ct)
    {
        var deadline = DateTimeOffset.UtcNow + limit;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                await send();
                return;
            }
            catch (InvalidQueryException e) when (DateTimeOffset.UtcNow < deadline
                && e.Message.Contains("Too many concurrent requests", StringComparison.OrdinalIgnoreCase))
            {
                await Task.Delay(retryDelay, ct);
            }
        }
    }

    /// <summary>
    /// Sends an <c>ALTER TABLE … ADD</c> until the column is there. A refused one is not judged by its text:
    /// the column is looked for, for up to <paramref name="lookLimit"/>, since another process may be adding
    /// it; a table that is not ACTIVE is waited for and the statement sent again, until <paramref name="limit"/>.
    /// A look without an answer is repeated until <paramref name="limit"/> too. Otherwise the refusal surfaces. When that wait gives up, the refusal is its cause.
    /// </summary>
    internal static async Task AlterUntilAddedAsync(Func<Task> alter, Func<Task<bool>> isAdded, Func<Task<bool>> isActive,
        Func<Task> waitActive, TimeSpan limit, TimeSpan lookLimit, TimeSpan lookDelay, CancellationToken ct)
    {
        var deadline = DateTimeOffset.UtcNow + limit;
        while (true)
        {
            try
            {
                await alter();
                return;
            }
            catch (InvalidQueryException refused)
            {
                var lookUntil = DateTimeOffset.UtcNow + lookLimit;
                while (true)
                {
                    bool? active = null;
                    try
                    {
                        if (await isAdded())
                            return;
                        // Also looked at after a delay: the status can still read ACTIVE just after an ALTER.
                        active = await isActive();
                    }
                    catch (Exception e) when (IsUnanswered(e))
                    {
                        // Not known, so neither busy nor refused for good.
                    }

                    if (active == false)
                        break;
                    if (DateTimeOffset.UtcNow >= (active == null ? deadline : lookUntil))
                        throw;
                    await Task.Delay(lookDelay, ct);
                }

                if (DateTimeOffset.UtcNow >= deadline)
                    throw;
                try
                {
                    await waitActive();
                }
                catch (InfrastructureException gaveUp)
                {
                    throw new InfrastructureException(gaveUp.Message, refused);
                }
            }
        }
    }

    /// <summary>Adds a value column. One that another process has just added, with the same type, is accepted.</summary>
    internal async Task AddColumnAsync(ISession session, string keyspace, string table, TimeSeriesColumn column, CancellationToken ct)
    {
        await AlterUntilAddedAsync(
            () => SchemaAsync(session, $"ALTER TABLE {keyspace}.{table} ADD {column.Name} {column.CqlType}", ct),
            async () =>
            {
                var columns = await ReadColumnsAsync(session, keyspace, table, ct);
                if (!columns.TryGetValue(column.Name, out var found))
                    return false;
                EnsureSameType(keyspace, table, column, found.Type);
                return true;
            },
            // Apache Cassandra has no table status.
            async () => _config.Flavor != CassandraFlavor.Keyspaces
                || IsActive(await ReadTableStatusAsync(session, keyspace, table, ct)),
            () => WaitForTableAsync(session, keyspace, table, ct),
            _config.Schema.ActivePollTimeout, ColumnLookLimit, ColumnLookDelay, ct);

        await WaitForTableAsync(session, keyspace, table, ct);
        if (_config.Flavor == CassandraFlavor.Keyspaces)
            await WaitForColumnAsync(session, keyspace, table, column.Name, ct);
    }

    private async Task AddMissingColumnsAsync(ISession session, string keyspace, ITimeSeriesTableDefinition table, CancellationToken ct)
    {
        Dictionary<string, (string Type, bool IsPrimaryKey)> columns = new();
        await WaitAsync(async () =>
        {
            columns = await ReadColumnsAsync(session, keyspace, table.Table, ct);
            return (columns.Count > 0, "no column listed");
        }, $"table {keyspace}.{table.Table} did not list its columns", ct);

        // Every column is checked before any is added, so a table that cannot work is not changed.
        var expectedKey = table.ColumnDefinitions.Where(c => c.IsPrimaryKey).Select(c => c.Name).ToHashSet(StringComparer.Ordinal);
        var unknownKey = columns.Where(c => c.Value.IsPrimaryKey && !expectedKey.Contains(c.Key))
            .Select(c => $"'{c.Key}'").Order(StringComparer.Ordinal).ToList();
        if (unknownKey.Count > 0)
            throw new InfrastructureException(
                $"Table {keyspace}.{table.Table} has primary key column(s) {string.Join(", ", unknownKey)} that the point type's key " +
                "does not have, so writes would fail: use another table name, or drop the table.");
        var missing = new List<TimeSeriesColumn>();
        foreach (var column in table.ColumnDefinitions)
        {
            var exists = columns.TryGetValue(column.Name, out var found);
            if (exists)
                EnsureSameType(keyspace, table.Table, column, found.Type);
            if (column.IsPrimaryKey && !(exists && found.IsPrimaryKey))
                throw new InfrastructureException(
                    $"Table {keyspace}.{table.Table} has no primary key column '{column.Name}', and a primary key cannot be changed: " +
                    "use another table name, or drop the table.");
            if (!exists)
                missing.Add(column);
        }

        foreach (var column in missing)
            await AddColumnAsync(session, keyspace, table.Table, column, ct);
    }

    private async Task<Dictionary<string, (string Type, bool IsPrimaryKey)>> ReadColumnsAsync(ISession session, string keyspace, string table, CancellationToken ct)
    {
        var rows = await ReadAsync(session, new SimpleStatement(
            "SELECT column_name, type, kind FROM system_schema.columns WHERE keyspace_name = ? AND table_name = ?", keyspace, table), ct);
        return rows.ToDictionary(
            row => row.GetValue<string>("column_name"),
            row => (row.GetValue<string>("type"), row.GetValue<string>("kind") is "partition_key" or "clustering"),
            StringComparer.Ordinal);
    }

    private static void EnsureSameType(string keyspace, string table, TimeSeriesColumn column, string actual)
    {
        // varchar is another name for text, and either may be reported.
        static string Canonical(string type) => type.Equals("varchar", StringComparison.OrdinalIgnoreCase) ? "text" : type.ToLowerInvariant();

        if (Canonical(actual) != Canonical(column.CqlType))
            throw new InfrastructureException(
                $"Column '{column.Name}' of table {keyspace}.{table} is {actual}, but the point type needs {column.CqlType}. " +
                "A column's type cannot be changed: map the property to a new column name.");
    }

    private async Task SchemaAsync(ISession session, string cql, CancellationToken ct)
    {
        await _schemaGate.WaitAsync(ct);
        try
        {
            await SendAsync(session, cql, ct);
        }
        finally
        {
            _schemaGate.Release();
        }
    }

    // Only with the gate held. Idempotent: a CREATE has IF NOT EXISTS, a DROP IF EXISTS, a TRUNCATE leaves a table
    // empty however often it is sent, and an ALTER refused because the first one was done after all is accepted by
    // AlterUntilAddedAsync.
    private Task SendAsync(ISession session, string cql, CancellationToken ct)
    {
        var limit = _config.Schema.ActivePollTimeout;
        return SendSchemaAsync(
            () => CassandraSessionFactory.ExecuteAsync(session, new SimpleStatement(cql).SetIdempotence(true), Deadline.After(limit), ct),
            limit, PollInterval, ct);
    }

    private Task<RowSet> ReadAsync(ISession session, SimpleStatement statement, CancellationToken ct)
        => CassandraSessionFactory.ExecuteAsync(session, statement.SetIdempotence(true), _sessions.StartRequest(), ct);

    // system_schema_mcs.keyspaces has no status: the row appears when the keyspace is ready.
    private Task WaitForKeyspaceAsync(ISession session, string keyspace, CancellationToken ct)
        => WaitAsync(async () =>
        {
            var rows = await ReadAsync(session, new SimpleStatement(
                "SELECT keyspace_name FROM system_schema_mcs.keyspaces WHERE keyspace_name = ?", keyspace), ct);
            return (rows.Any(), "missing");
        }, $"Amazon Keyspaces keyspace {keyspace} did not appear", ct);

    // Apache Cassandra has nothing to wait for: its schema statements return when the change is made.
    private Task WaitForTableAsync(ISession session, string keyspace, string table, CancellationToken ct)
        => _config.Flavor != CassandraFlavor.Keyspaces
            ? Task.CompletedTask
            : WaitAsync(async () =>
            {
                var status = await ReadTableStatusAsync(session, keyspace, table, ct);
                return (IsActive(status), status ?? "missing");
            }, $"Amazon Keyspaces table {keyspace}.{table} did not become ACTIVE", ct);

    private async Task<string?> ReadTableStatusAsync(ISession session, string keyspace, string table, CancellationToken ct)
    {
        var rows = await ReadAsync(session, new SimpleStatement(
            "SELECT status FROM system_schema_mcs.tables WHERE keyspace_name = ? AND table_name = ?", keyspace, table), ct);
        return rows.FirstOrDefault()?.GetValue<string>("status");
    }

    /// <summary>The server took too long or could not be reached, which can be over a moment later.</summary>
    private static bool IsUnanswered(Exception e) => e is TimeoutException or DataSourceUnavailableException;

    private static bool IsActive(string? status) => Is(status, "ACTIVE");

    // Not listed, or listed as dropped. One still being dropped is not gone.
    private static bool IsGone(string? status) => status == null || Is(status, "DELETED");

    private static bool Is(string? status, string expected) => string.Equals(status, expected, StringComparison.OrdinalIgnoreCase);

    // A table can read ACTIVE before an added column can be used.
    private Task WaitForColumnAsync(ISession session, string keyspace, string table, string column, CancellationToken ct)
        => WaitAsync(async () =>
        {
            try
            {
                await ReadAsync(session, new SimpleStatement($"SELECT {column} FROM {keyspace}.{table} LIMIT 1"), ct);
                return (true, string.Empty);
            }
            catch (InvalidQueryException e)
            {
                return (false, e.Message);
            }
        }, $"Amazon Keyspaces column {column} of table {keyspace}.{table} did not become usable", ct);

    private Task WaitAsync(Func<Task<(bool Done, string Last)>> check, string failure, CancellationToken ct)
        => WaitAsync(check, failure, _config.Schema.ActivePollTimeout, PollInterval, ct);

    // A check without an answer is not the end of the wait: a table may have been dropped and must be made again.
    private static async Task WaitAsync(Func<Task<(bool Done, string Last)>> check, string failure, TimeSpan limit,
        TimeSpan pollInterval, CancellationToken ct)
    {
        var deadline = DateTimeOffset.UtcNow + limit;
        Exception? unanswered = null;
        var last = "not read";
        while (true)
        {
            try
            {
                (var done, last) = await check();
                if (done)
                    return;
            }
            catch (Exception e) when (IsUnanswered(e))
            {
                unanswered = e;
            }

            if (DateTimeOffset.UtcNow >= deadline)
                throw new InfrastructureException($"{failure} within {limit} (last status: {last}).", unanswered!);
            await Task.Delay(pollInterval, ct);
        }
    }
}
