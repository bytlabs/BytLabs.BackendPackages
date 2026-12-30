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
/// </remarks>
public interface ICassandraSchemaManager
{
    /// <summary>The DDL for one tenant: keyspace, then every table; <c>;\n</c>-separated.</summary>
    string GenerateCql(string tenantId);

    /// <summary>
    /// Creates the tenant's keyspace and tables if missing, and adds missing value columns to existing
    /// tables (on Keyspaces, waits until ACTIVE). A column the point type no longer has is left alone.
    /// </summary>
    /// <exception cref="InfrastructureException">A column has another type than the point's property, or a
    /// primary key column is missing: neither can be changed, so the table is left as it is.</exception>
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
        var session = _sessions.GetSession();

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

    /// <summary>Adds a value column. One that another process has just added, with the same type, is accepted.</summary>
    internal async Task AddColumnAsync(ISession session, string keyspace, string table, TimeSeriesColumn column, CancellationToken ct)
    {
        try
        {
            await SchemaAsync(session, $"ALTER TABLE {keyspace}.{table} ADD {column.Name} {column.CqlType}", ct);
        }
        catch (InvalidQueryException)
        {
            await WaitForTableAsync(session, keyspace, table, ct);
            var columns = await ReadColumnsAsync(session, keyspace, table);
            if (!columns.TryGetValue(column.Name, out var found))
                throw;
            EnsureSameType(keyspace, table, column, found.Type);
        }

        await WaitForTableAsync(session, keyspace, table, ct);
        if (_config.Flavor == CassandraFlavor.Keyspaces)
            await WaitForColumnAsync(session, keyspace, table, column.Name, ct);
    }

    private async Task AddMissingColumnsAsync(ISession session, string keyspace, ITimeSeriesTableDefinition table, CancellationToken ct)
    {
        Dictionary<string, (string Type, bool IsPrimaryKey)> columns = new();
        await WaitAsync(async () =>
        {
            columns = await ReadColumnsAsync(session, keyspace, table.Table);
            return (columns.Count > 0, "no column listed");
        }, $"table {keyspace}.{table.Table} did not list its columns", ct);

        // Every column is checked before any is added, so a table that cannot work is not changed.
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

    private static async Task<Dictionary<string, (string Type, bool IsPrimaryKey)>> ReadColumnsAsync(ISession session, string keyspace, string table)
    {
        var rows = await session.ExecuteAsync(new SimpleStatement(
            "SELECT column_name, type, kind FROM system_schema.columns WHERE keyspace_name = ? AND table_name = ?", keyspace, table));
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
            await SendSchemaAsync(() => session.ExecuteAsync(new SimpleStatement(cql)), _config.Schema.ActivePollTimeout, PollInterval, ct);
        }
        finally
        {
            _schemaGate.Release();
        }
    }

    // system_schema_mcs.keyspaces has no status: the row appears when the keyspace is ready.
    private Task WaitForKeyspaceAsync(ISession session, string keyspace, CancellationToken ct)
        => WaitAsync(async () =>
        {
            var rows = await session.ExecuteAsync(new SimpleStatement(
                "SELECT keyspace_name FROM system_schema_mcs.keyspaces WHERE keyspace_name = ?", keyspace));
            return (rows.Any(), "missing");
        }, $"Amazon Keyspaces keyspace {keyspace} did not appear", ct);

    // Apache Cassandra has nothing to wait for: its schema statements return when the change is made.
    private Task WaitForTableAsync(ISession session, string keyspace, string table, CancellationToken ct)
        => _config.Flavor != CassandraFlavor.Keyspaces
            ? Task.CompletedTask
            : WaitAsync(async () =>
            {
                var rows = await session.ExecuteAsync(new SimpleStatement(
                    "SELECT status FROM system_schema_mcs.tables WHERE keyspace_name = ? AND table_name = ?", keyspace, table));
                var status = rows.FirstOrDefault()?.GetValue<string>("status");
                return (string.Equals(status, "ACTIVE", StringComparison.OrdinalIgnoreCase), status ?? "missing");
            }, $"Amazon Keyspaces table {keyspace}.{table} did not become ACTIVE", ct);

    // A table can read ACTIVE before an added column can be used.
    private Task WaitForColumnAsync(ISession session, string keyspace, string table, string column, CancellationToken ct)
        => WaitAsync(async () =>
        {
            try
            {
                await session.ExecuteAsync(new SimpleStatement($"SELECT {column} FROM {keyspace}.{table} LIMIT 1"));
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
