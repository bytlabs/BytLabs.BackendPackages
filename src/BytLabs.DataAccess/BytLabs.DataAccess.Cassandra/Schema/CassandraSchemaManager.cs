using BytLabs.DataAccess.Cassandra.Configuration;
using BytLabs.DataAccess.Cassandra.Session;
using BytLabs.DataAccess.Cassandra.Tenancy;
using BytLabs.Infrastructure.Exceptions;
using Cassandra;
using GuardClauses;

namespace BytLabs.DataAccess.Cassandra.Schema;

/// <summary>
/// Creates a tenant's keyspace and every registered time-series table in it.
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

    /// <summary>Creates the tenant's keyspace and tables if missing (on Keyspaces, waits until ACTIVE).</summary>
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
        return string.Join(";\n", new[] { KeyspaceCql(keyspace) }.Concat(_tables.Select(t => t.CreateTableCql(keyspace)))) + ";\n";
    }

    /// <inheritdoc />
    public async Task EnsureTenantSchemaAsync(string tenantId, CancellationToken ct)
    {
        var keyspace = _keyspaces.ResolveFor(tenantId);
        var session = _sessions.GetSession();

        await session.ExecuteAsync(new SimpleStatement(KeyspaceCql(keyspace)));
        if (_config.Flavor == CassandraFlavor.Keyspaces)
            await WaitActiveAsync(session, "SELECT status FROM system_schema_mcs.keyspaces WHERE keyspace_name = ?", [keyspace], $"keyspace {keyspace}", ct);

        foreach (var table in _tables)
        {
            ct.ThrowIfCancellationRequested();
            await session.ExecuteAsync(new SimpleStatement(table.CreateTableCql(keyspace)));
            if (_config.Flavor == CassandraFlavor.Keyspaces)
                await WaitActiveAsync(session, "SELECT status FROM system_schema_mcs.tables WHERE keyspace_name = ? AND table_name = ?",
                    [keyspace, table.Table], $"table {keyspace}.{table.Table}", ct);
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

    private async Task WaitActiveAsync(ISession session, string cql, object[] values, string what, CancellationToken ct)
    {
        var deadline = DateTimeOffset.UtcNow + _config.Schema.ActivePollTimeout;
        while (true)
        {
            var rows = await session.ExecuteAsync(new SimpleStatement(cql, values));
            var status = rows.FirstOrDefault()?.GetValue<string>("status");
            if (string.Equals(status, "ACTIVE", StringComparison.OrdinalIgnoreCase))
                return;
            if (DateTimeOffset.UtcNow >= deadline)
                throw new InfrastructureException($"Amazon Keyspaces {what} did not become ACTIVE within {_config.Schema.ActivePollTimeout} (last status: {status ?? "missing"}).");
            await Task.Delay(PollInterval, ct);
        }
    }
}
