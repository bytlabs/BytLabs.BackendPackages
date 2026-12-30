using BytLabs.DataAccess.Cassandra.Configuration;
using BytLabs.DataAccess.Cassandra.Schema;
using BytLabs.DataAccess.Cassandra.Session;
using BytLabs.DataAccess.Cassandra.Tenancy;
using BytLabs.DataAccess.Cassandra.Test.Model;
using BytLabs.DataAccess.Cassandra.TimeSeries;
using Cassandra;

namespace BytLabs.DataAccess.Cassandra.Test;

/// <summary>
/// A sensor-reading repository over the fixture container, with its schema created for every tenant.
/// </summary>
public sealed class TimeSeriesHarness : IDisposable
{
    private TimeSeriesHarness(CassandraDatabaseConfiguration config, CassandraSessionFactory sessions, ISession session, TestTenants tenants,
        TimeSeriesTableMap<SensorReading, SensorKey> map, CassandraTimeSeriesRepository<SensorReading, SensorKey> repository)
    {
        Config = config;
        Sessions = sessions;
        Session = session;
        Tenants = tenants;
        Map = map;
        Repository = repository;
    }

    public CassandraDatabaseConfiguration Config { get; }
    public CassandraSessionFactory Sessions { get; }
    public TestTenants Tenants { get; }
    public TimeSeriesTableMap<SensorReading, SensorKey> Map { get; }
    public CassandraTimeSeriesRepository<SensorReading, SensorKey> Repository { get; }
    public ISession Session { get; }

    public string KeyspaceOf(string tenant) => new CassandraKeyspaceResolver(Config, null).ResolveFor(tenant);

    /// <summary>A repository over the same table with another session.</summary>
    public CassandraTimeSeriesRepository<SensorReading, SensorKey> RepositoryOver(CassandraSessionFactory sessions)
        => new(sessions, new PreparedStatementCache(sessions), new CassandraKeyspaceResolver(Config, Tenants), Map, Map.Options, Config);

    public static Task<TimeSeriesHarness> CreateAsync(
        CassandraFixture cassandra,
        string table,
        Action<TimeSeriesOptionsBuilder<SensorReading, SensorKey>>? configure = null,
        params string[] tenants)
        => CreateAsync(cassandra.Config("bytlabs_ts", tenants.Length == 0 ? ["Test"] : tenants), table, configure);

    public static async Task<TimeSeriesHarness> CreateAsync(
        CassandraDatabaseConfiguration config,
        string table,
        Action<TimeSeriesOptionsBuilder<SensorReading, SensorKey>>? configure = null)
    {
        var builder = new TimeSeriesOptionsBuilder<SensorReading, SensorKey>().Table(table);
        configure?.Invoke(builder);
        var options = builder.Build();
        var map = new TimeSeriesTableMap<SensorReading, SensorKey>(options);
        var sessions = new CassandraSessionFactory(config);
        await new CassandraSchemaManager(config, new CassandraKeyspaceResolver(config, null), sessions, [map]).EnsureAllTenantsAsync(CancellationToken.None);

        var current = new TestTenants(config.Tenants[0].TenantId);
        var repository = new CassandraTimeSeriesRepository<SensorReading, SensorKey>(
            sessions, new PreparedStatementCache(sessions), new CassandraKeyspaceResolver(config, current), map, options, config);
        return new TimeSeriesHarness(config, sessions, await sessions.GetSessionAsync(CancellationToken.None), current, map, repository);
    }

    /// <summary>Raw rows of one device in one tenant's table (test-only ALLOW FILTERING).</summary>
    public async Task<List<Row>> RowsAsync(string tenant, Guid deviceId, string select = "*")
    {
        var rs = await Session.ExecuteAsync(new SimpleStatement(
            $"SELECT {select} FROM {KeyspaceOf(tenant)}.{Map.Table} WHERE device_id = ? ALLOW FILTERING", deviceId));
        return rs.ToList();
    }

    public void Dispose() => Sessions.Dispose();
}
