using BytLabs.DataAccess.Cassandra.Configuration;
using BytLabs.DataAccess.Cassandra.Schema;
using BytLabs.DataAccess.Cassandra.Session;
using BytLabs.DataAccess.Cassandra.Tenancy;
using BytLabs.DataAccess.Cassandra.Test.Model;
using BytLabs.DataAccess.Cassandra.TimeSeries;
using BytLabs.Domain.TimeSeries;
using BytLabs.Infrastructure.Exceptions;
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

    [Theory]
    [InlineData(CassandraFlavor.Cassandra, false)]
    [InlineData(CassandraFlavor.Keyspaces, true)]
    public void GenerateCql_switches_ttl_on_for_keyspaces_only(CassandraFlavor flavor, bool switchedOn)
    {
        var config = new CassandraDatabaseConfiguration { Flavor = flavor, Tenants = [new() { TenantId = "Test" }], ContactPoints = ["x"] };
        using var sessions = new CassandraSessionFactory(config);
        var cql = new CassandraSchemaManager(config, new CassandraKeyspaceResolver(config, null), sessions, [SensorTable()]).GenerateCql("Test");

        cql.Contains("CUSTOM_PROPERTIES = {'ttl':{'status':'enabled'}}").Should().Be(switchedOn);
    }

    [Fact, Trait("Category", "Cassandra")]
    public async Task A_missing_column_is_added()
    {
        using var h = new Schema(cassandra, "bytlabs_add");
        var before = Table<GrowingReading, SensorKey>();
        await h.EnsureAsync(before);
        var device = Guid.NewGuid();
        // Recent, because LatestAsync looks back 30 days at most; whole seconds read back unchanged.
        var at = DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.ToUnixTimeSeconds() - 60);
        await h.Repository(before).AppendAsync(new GrowingReading(device, "temp", at, 1.5), CancellationToken.None);

        var after = Table<GrownReading, SensorKey>();
        await h.EnsureAsync(after);
        var repository = h.Repository(after);
        await repository.AppendAsync(new GrownReading(device, "temp", at.AddSeconds(1), 2.5, 7), CancellationToken.None);

        var points = await repository.LatestAsync(new SensorKey(device, "temp"), 10, at, CancellationToken.None);
        points.Should().BeEquivalentTo(new[]
        {
            new GrownReading(device, "temp", at.AddSeconds(1), 2.5, 7),
            new GrownReading(device, "temp", at, 1.5, 0)
        });
    }

    [Fact, Trait("Category", "Cassandra")]
    public async Task A_changed_type_throws_and_names_the_column()
    {
        using var h = new Schema(cassandra, "bytlabs_retype");
        await h.EnsureAsync(Table<GrowingReading, SensorKey>());
        var before = await h.ColumnsAsync();

        var act = () => h.EnsureAsync(Table<RetypedReading, SensorKey>());

        await act.Should().ThrowAsync<InfrastructureException>().WithMessage("*'reading'*double*text*");
        (await h.ColumnsAsync()).Should().BeEquivalentTo(before);
    }

    [Fact, Trait("Category", "Cassandra")]
    public async Task A_missing_key_column_throws_and_names_it()
    {
        using var h = new Schema(cassandra, "bytlabs_nokey");
        await h.EnsureAsync(Table<GrowingReading, SensorKey>());
        var before = await h.ColumnsAsync();

        var act = () => h.EnsureAsync(Table<SiteReading, SiteKey>());

        await act.Should().ThrowAsync<InfrastructureException>().WithMessage("*key column 'site'*");
        (await h.ColumnsAsync()).Should().BeEquivalentTo(before);
    }

    [Fact, Trait("Category", "Cassandra")]
    public async Task A_key_column_that_is_only_a_value_column_throws_and_names_it()
    {
        using var h = new Schema(cassandra, "bytlabs_valuekey");
        await h.EnsureAsync(Table<SensorReading, SensorKey>());

        var act = () => h.EnsureAsync(Table<SensorReading, SensorKey>(b => b.Discriminator(p => p.Sequence)));

        await act.Should().ThrowAsync<InfrastructureException>().WithMessage("*key column 'sequence'*");
    }

    [Fact, Trait("Category", "Cassandra")]
    public async Task A_column_the_type_no_longer_has_is_left_alone()
    {
        using var h = new Schema(cassandra, "bytlabs_leftover");
        await h.EnsureAsync(Table<GrownReading, SensorKey>());

        await h.EnsureAsync(Table<GrowingReading, SensorKey>());

        (await h.ColumnsAsync()).Should().Contain("level int");
    }

    [Fact, Trait("Category", "Cassandra")]
    public async Task Two_managers_adding_the_same_column_both_succeed()
    {
        using var first = new Schema(cassandra, "bytlabs_race");
        using var second = new Schema(cassandra, "bytlabs_race");
        await first.EnsureAsync(Table<GrowingReading, SensorKey>());

        await Task.WhenAll(
            first.EnsureAsync(Table<GrownReading, SensorKey>()),
            second.EnsureAsync(Table<GrownReading, SensorKey>()));

        (await first.ColumnsAsync()).Should().Contain("level int");
    }

    [Fact, Trait("Category", "Cassandra")]
    public async Task A_column_that_was_added_meanwhile_is_accepted_only_with_the_same_type()
    {
        using var h = new Schema(cassandra, "bytlabs_added");
        await h.EnsureAsync(Table<GrownReading, SensorKey>());
        var manager = h.Manager();

        var same = () => manager.AddColumnAsync(h.Session, h.Keyspace, "growing", new TimeSeriesColumn("level", "int", false), CancellationToken.None);
        var other = () => manager.AddColumnAsync(h.Session, h.Keyspace, "growing", new TimeSeriesColumn("level", "text", false), CancellationToken.None);

        await same.Should().NotThrowAsync();
        await other.Should().ThrowAsync<InfrastructureException>().WithMessage("*'level'*int*text*");
    }

    [Fact]
    public async Task A_busy_schema_change_is_tried_again()
    {
        var calls = 0;

        await CassandraSchemaManager.SendSchemaAsync(
            () => ++calls < 3 ? Task.FromException(Busy()) : Task.CompletedTask,
            TimeSpan.FromMinutes(1), TimeSpan.Zero, CancellationToken.None);

        calls.Should().Be(3);
    }

    [Fact]
    public async Task Another_refused_schema_change_surfaces_at_once()
    {
        var calls = 0;

        var act = () => CassandraSchemaManager.SendSchemaAsync(
            () =>
            {
                calls++;
                return Task.FromException(new InvalidQueryException("Unknown type"));
            },
            TimeSpan.FromMinutes(1), TimeSpan.Zero, CancellationToken.None);

        await act.Should().ThrowAsync<InvalidQueryException>().WithMessage("Unknown type");
        calls.Should().Be(1);
    }

    [Fact]
    public async Task A_schema_change_still_busy_at_the_time_limit_surfaces()
    {
        var act = () => CassandraSchemaManager.SendSchemaAsync(
            () => Task.FromException(Busy()), TimeSpan.Zero, TimeSpan.Zero, CancellationToken.None);

        await act.Should().ThrowAsync<InvalidQueryException>();
    }

    private static InvalidQueryException Busy() => new("Too many concurrent requests from a single subscriber");

    /// <summary>A map of <typeparamref name="TPoint"/> onto the one table these tests share.</summary>
    private static TimeSeriesTableMap<TPoint, TKey> Table<TPoint, TKey>(Action<TimeSeriesOptionsBuilder<TPoint, TKey>>? configure = null)
        where TPoint : ITimeSeriesPoint<TKey>
    {
        var builder = new TimeSeriesOptionsBuilder<TPoint, TKey>().Table("growing");
        configure?.Invoke(builder);
        return new TimeSeriesTableMap<TPoint, TKey>(builder.Build());
    }

    /// <summary>One tenant keyspace with its own session, as one process would have.</summary>
    private sealed class Schema(CassandraFixture cassandra, string prefix) : IDisposable
    {
        private readonly CassandraDatabaseConfiguration _config = cassandra.Config(prefix, "Test");
        private CassandraSessionFactory? _sessions;

        private CassandraSessionFactory Sessions => _sessions ??= new CassandraSessionFactory(_config);

        public ISession Session => Sessions.GetSession();

        public string Keyspace => new CassandraKeyspaceResolver(_config, null).ResolveFor("Test");

        public CassandraSchemaManager Manager(params ITimeSeriesTableDefinition[] tables)
            => new(_config, new CassandraKeyspaceResolver(_config, null), Sessions, tables);

        public Task EnsureAsync(ITimeSeriesTableDefinition table) => Manager(table).EnsureTenantSchemaAsync("Test", CancellationToken.None);

        public CassandraTimeSeriesRepository<TPoint, TKey> Repository<TPoint, TKey>(TimeSeriesTableMap<TPoint, TKey> map)
            where TPoint : ITimeSeriesPoint<TKey>
            => new(Sessions, new PreparedStatementCache(Sessions), new CassandraKeyspaceResolver(_config, new TestTenants("Test")),
                map, map.Options, _config);

        public async Task<List<string>> ColumnsAsync()
        {
            var rows = await Session.ExecuteAsync(new SimpleStatement(
                "SELECT column_name, type FROM system_schema.columns WHERE keyspace_name = ? AND table_name = ?", Keyspace, "growing"));
            return rows.Select(r => $"{r.GetValue<string>("column_name")} {r.GetValue<string>("type")}").ToList();
        }

        public void Dispose() => _sessions?.Dispose();
    }
}
