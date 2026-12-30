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
/// to apply the same DDL out of band in production. Offboarding a tenant is <c>DROP KEYSPACE</c>;
/// there is deliberately no API for it.
/// <see cref="GenerateCql"/> only creates: it gives no <c>ALTER TABLE</c> for the columns a type has gained,
/// and on Keyspaces it does not switch TTL on for a table that already exists without it.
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
        var session = await _sessions.GetSessionAsync(ct);

        await SchemaAsync(session, KeyspaceCql(keyspace), ct);
        if (_config.Flavor == CassandraFlavor.Keyspaces)
            await WaitForKeyspaceAsync(session, keyspace, ct);

        foreach (var table in _tables)
        {
            ct.ThrowIfCancellationRequested();
            await SchemaAsync(session, table.CreateTableCql(keyspace, _config.Flavor), ct);
            await WaitForTableAsync(session, keyspace, table.Table, ct);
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
    /// Otherwise the refusal surfaces.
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
            catch (InvalidQueryException)
            {
                var lookUntil = DateTimeOffset.UtcNow + lookLimit;
                while (true)
                {
                    if (await isAdded())
                        return;
                    // Also looked at after a delay: the status can still read ACTIVE just after an ALTER.
                    if (!await isActive())
                        break;
                    if (DateTimeOffset.UtcNow >= lookUntil)
                        throw;
                    await Task.Delay(lookDelay, ct);
                }

                if (DateTimeOffset.UtcNow >= deadline)
                    throw;
                await waitActive();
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
            var limit = _config.Schema.ActivePollTimeout;
            // Idempotent: a CREATE has IF NOT EXISTS, and an ALTER refused because the first one was done after
            // all is accepted by AlterUntilAddedAsync.
            await SendSchemaAsync(
                () => CassandraSessionFactory.ExecuteAsync(session, new SimpleStatement(cql).SetIdempotence(true), Deadline.After(limit), ct),
                limit, PollInterval, ct);
        }
        finally
        {
            _schemaGate.Release();
        }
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

    private static bool IsActive(string? status) => string.Equals(status, "ACTIVE", StringComparison.OrdinalIgnoreCase);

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

    private async Task WaitAsync(Func<Task<(bool Done, string Last)>> check, string failure, CancellationToken ct)
    {
        var deadline = DateTimeOffset.UtcNow + _config.Schema.ActivePollTimeout;
        while (true)
        {
            var (done, last) = await check();
            if (done)
                return;
            if (DateTimeOffset.UtcNow >= deadline)
                throw new InfrastructureException($"{failure} within {_config.Schema.ActivePollTimeout} (last status: {last}).");
            await Task.Delay(PollInterval, ct);
        }
    }
}
