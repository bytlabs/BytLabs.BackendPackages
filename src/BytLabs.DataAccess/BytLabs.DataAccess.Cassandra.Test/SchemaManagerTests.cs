using BytLabs.DataAccess.Cassandra.Configuration;
using BytLabs.DataAccess.Cassandra.Schema;
using BytLabs.DataAccess.Cassandra.Session;
using BytLabs.DataAccess.Cassandra.Tenancy;
using BytLabs.DataAccess.Cassandra.Test.Model;
using BytLabs.DataAccess.Cassandra.TimeSeries;
using Cassandra;
using FluentAssertions;

namespace BytLabs.DataAccess.Cassandra.Test;

[Collection("cassandra")]
public class SchemaManagerTests(CassandraFixture cassandra)
{
    private static TimeSeriesTableMap<SensorReading, SensorKey> SensorTable()
        => new(new TimeSeriesOptionsBuilder<SensorReading, SensorKey>().Table("sensor_readings").Build());

    [Fact, Trait("Category", "Cassandra")]
    public async Task EnsureTenantSchema_creates_keyspace_and_table()
    {
        var config = cassandra.Config("bytlabs_it", "Test");
        using var sessions = new CassandraSessionFactory(config);
        var manager = new CassandraSchemaManager(config, new CassandraKeyspaceResolver(config, null), sessions, [SensorTable()]);

        await manager.EnsureTenantSchemaAsync("Test", CancellationToken.None);

        var rows = await sessions.GetSession().ExecuteAsync(new SimpleStatement(
            "SELECT table_name FROM system_schema.tables WHERE keyspace_name = ?", "bytlabs_it_test"));
        rows.Select(r => r.GetValue<string>("table_name")).Should().Contain("sensor_readings");
    }

    [Fact, Trait("Category", "Cassandra")]
    public async Task EnsureTenantSchema_is_idempotent()
    {
        var config = cassandra.Config("bytlabs_idem", "Test");
        using var sessions = new CassandraSessionFactory(config);
        var manager = new CassandraSchemaManager(config, new CassandraKeyspaceResolver(config, null), sessions, [SensorTable()]);

        await manager.EnsureTenantSchemaAsync("Test", CancellationToken.None);
        var again = () => manager.EnsureTenantSchemaAsync("Test", CancellationToken.None);

        await again.Should().NotThrowAsync();
    }

    [Fact]
    public void GenerateCql_for_cassandra_uses_simple_strategy_and_lists_every_table()
    {
        var config = new CassandraDatabaseConfiguration { KeyspacePrefix = "mstemplate", Tenants = [new() { TenantId = "Test" }], ContactPoints = ["x"] };
        using var sessions = new CassandraSessionFactory(config);
        var cql = new CassandraSchemaManager(config, new CassandraKeyspaceResolver(config, null), sessions, [SensorTable()]).GenerateCql("Test");

        cql.Should().Contain("CREATE KEYSPACE IF NOT EXISTS mstemplate_test WITH replication = {'class':'SimpleStrategy','replication_factor':1}")
            .And.Contain("CREATE TABLE IF NOT EXISTS mstemplate_test.sensor_readings");
    }

    [Fact]
    public void GenerateCql_for_keyspaces_uses_single_region_strategy()
    {
        var config = new CassandraDatabaseConfiguration
        {
            Flavor = CassandraFlavor.Keyspaces, KeyspacePrefix = "mstemplate", Tenants = [new() { TenantId = "Test" }], ContactPoints = ["x"]
        };
        using var sessions = new CassandraSessionFactory(config);
        new CassandraSchemaManager(config, new CassandraKeyspaceResolver(config, null), sessions, [SensorTable()])
            .GenerateCql("Test").Should().Contain("SingleRegionStrategy");
    }
}
