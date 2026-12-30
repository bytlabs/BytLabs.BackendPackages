using System.Net;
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
using Moq;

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

        var rows = await sessions.ExecuteAsync(new SimpleStatement(
            "SELECT table_name FROM system_schema.tables WHERE keyspace_name = ?", "bytlabs_it_test"), CancellationToken.None);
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
    public async Task Clear_empties_every_table_of_one_tenant()
    {
        using var h = new Clearing(cassandra, "bytlabs_clear");
        await h.Manager.EnsureAllTenantsAsync(CancellationToken.None);
        await h.WriteAsync("Test");
        await h.WriteAsync("Other");
        // A table that is not registered on this source.
        await h.ExecuteAsync($"CREATE TABLE IF NOT EXISTS {h.Keyspace("Test")}.by_hand (id int PRIMARY KEY)");
        await h.ExecuteAsync($"INSERT INTO {h.Keyspace("Test")}.by_hand (id) VALUES (1)");

        await h.Manager.ClearTenantAsync("Test", CancellationToken.None);

        (await h.CountsAsync("Test")).Should().Equal(0, 0);
        (await h.CountsAsync("Other")).Should().Equal(1, 1);
        (await h.ExecuteAsync($"SELECT id FROM {h.Keyspace("Test")}.by_hand")).Should().ContainSingle();

        // The same repositories, with their prepared statements, go on working.
        await h.WriteAsync("Test");
        (await h.CountsAsync("Test")).Should().Equal(1, 1);
    }

    [Fact, Trait("Category", "Cassandra")]
    public async Task Clear_a_tenant_without_a_schema_makes_it()
    {
        using var h = new Clearing(cassandra, "bytlabs_clearnew");

        await h.Manager.ClearTenantAsync("Test", CancellationToken.None);

        var rows = await h.ExecuteAsync(
            $"SELECT table_name FROM system_schema.tables WHERE keyspace_name = '{h.Keyspace("Test")}'");
        rows.Select(r => r.GetValue<string>("table_name")).Should().BeEquivalentTo("c_one", "c_two");
    }

    [Fact, Trait("Category", "Cassandra")]
    public async Task Clear_of_an_unknown_tenant_throws_and_deletes_nothing()
    {
        using var h = new Clearing(cassandra, "bytlabs_clearunknown");
        await h.Manager.EnsureAllTenantsAsync(CancellationToken.None);
        await h.WriteAsync("Test");

        var act = () => h.Manager.ClearTenantAsync("test", CancellationToken.None);

        await act.Should().ThrowAsync<InfrastructureException>().WithMessage("*'test'*");
        (await h.CountsAsync("Test")).Should().Equal(1, 1);
    }

    // Amazon Keyspaces drops and creates tables in the background, and a clear can have stopped in between.
    [Theory]
    // Stopped while the table was being dropped: nothing is sent until it is gone.
    [InlineData(new[] { "DELETING", "DELETING", null, "CREATING", "ACTIVE" }, 1, 2)]
    [InlineData(new[] { "ACTIVE", "ACTIVE" }, 1, 0)]
    // Listed as before for a moment after the drop, then gone: it is created again.
    [InlineData(new[] { "ACTIVE", "DELETING", null, "ACTIVE" }, 2, 0)]
    public async Task A_table_is_created_until_it_is_active(string?[] statuses, int creates, int readsBeforeCreate)
    {
        var reads = 0;
        var sent = new List<int>();

        await CassandraSchemaManager.CreateUntilActiveAsync(
            () => Task.FromResult(statuses[reads++]),
            () =>
            {
                // The reads after the first one that found the table no longer being dropped.
                sent.Add(Math.Max(0, reads - 1));
                return Task.CompletedTask;
            },
            "t", TimeSpan.FromMinutes(1), TimeSpan.Zero, CancellationToken.None);

        sent.Should().HaveCount(creates);
        sent[0].Should().Be(readsBeforeCreate);
        reads.Should().Be(statuses.Length);
    }

    [Fact]
    public async Task A_refused_create_of_a_table_that_is_on_its_way_is_not_an_error()
    {
        string?[] statuses = [null, null, "CREATING", "ACTIVE"];
        var reads = 0;
        var creates = 0;

        await CassandraSchemaManager.CreateUntilActiveAsync(
            () => Task.FromResult(statuses[reads++]),
            () => ++creates > 1 ? Task.FromException(new InvalidQueryException("some text")) : Task.CompletedTask,
            "t", TimeSpan.FromMinutes(1), TimeSpan.Zero, CancellationToken.None);

        reads.Should().Be(4);
        creates.Should().Be(2);
    }

    [Theory]
    // The first CREATE itself, at once; one sent again, when the table is still missing at the time limit.
    [InlineData(1, 1)]
    [InlineData(2, 2)]
    public async Task A_refused_create_of_a_table_that_stays_missing_surfaces(int refusedFrom, int sent)
    {
        var creates = 0;

        var act = () => CassandraSchemaManager.CreateUntilActiveAsync(
            () => Task.FromResult<string?>(null),
            () => ++creates >= refusedFrom ? Task.FromException(new InvalidQueryException("some text")) : Task.CompletedTask,
            "t", TimeSpan.FromMilliseconds(30), TimeSpan.FromMilliseconds(50), CancellationToken.None);

        await act.Should().ThrowAsync<InvalidQueryException>().WithMessage("some text");
        creates.Should().Be(sent);
    }

    public static TheoryData<Exception> UnansweredReads() => new()
    {
        new TimeoutException("no answer"),
        new DataSourceUnavailableException("Cassandra cannot be reached.", new NoHostAvailableException(new Dictionary<IPEndPoint, Exception>())),
    };

    [Theory, MemberData(nameof(UnansweredReads))]
    public async Task A_status_read_without_an_answer_is_not_the_end_of_the_wait(Exception unanswered)
    {
        // One in each of the two waits. In the second it must not read as "gone": that would create the table again.
        object?[] reads = [unanswered, null, unanswered, "CREATING", unanswered, "ACTIVE"];
        var read = 0;
        var creates = 0;

        await CassandraSchemaManager.CreateUntilActiveAsync(
            () => reads[read++] is var next && next is Exception e ? Task.FromException<string?>(e) : Task.FromResult((string?)next),
            () =>
            {
                creates++;
                return Task.CompletedTask;
            },
            "t", TimeSpan.FromMinutes(1), TimeSpan.Zero, CancellationToken.None);

        read.Should().Be(reads.Length);
        creates.Should().Be(1);
    }

    [Theory]
    [InlineData(0, "*was not dropped*")]
    [InlineData(1, "*did not become ACTIVE*")]
    public async Task A_wait_that_gives_up_keeps_the_last_unanswered_read_as_its_cause(int answered, string message)
    {
        var read = 0;
        Exception? last = null;

        var act = () => CassandraSchemaManager.CreateUntilActiveAsync(
            () => read++ < answered ? Task.FromResult<string?>(null) : Task.FromException<string?>(last = new TimeoutException($"read {read}")),
            () => Task.CompletedTask,
            "t", TimeSpan.FromMilliseconds(30), TimeSpan.FromMilliseconds(10), CancellationToken.None);

        (await act.Should().ThrowExactlyAsync<InfrastructureException>().WithMessage(message)).Which.InnerException.Should().BeSameAs(last);
        read.Should().BeGreaterThan(answered + 1);
    }

    [Fact]
    public async Task Another_error_of_a_status_read_surfaces_at_once()
    {
        var act = () => CassandraSchemaManager.CreateUntilActiveAsync(
            () => Task.FromException<string?>(new UnauthorizedException("no")), () => Task.CompletedTask,
            "t", TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(1), CancellationToken.None);

        await act.Should().ThrowAsync<UnauthorizedException>();
    }

    [Fact]
    public async Task A_clear_that_loses_the_connection_after_the_drop_still_creates_the_table()
    {
        var sent = new List<string>();
        var session = new Mock<ISession>();
        session.Setup(s => s.ExecuteAsync(It.IsAny<IStatement>())).Returns((IStatement statement) =>
        {
            sent.Add(((SimpleStatement)statement).QueryString);
            // The first look at the status, right after the drop.
            return sent.Count == 2
                ? Task.FromException<RowSet>(new NoHostAvailableException(new Dictionary<IPEndPoint, Exception>()))
                : Task.FromResult(new RowSet());
        });
        var config = new CassandraDatabaseConfiguration
        {
            Flavor = CassandraFlavor.Keyspaces, ContactPoints = ["x"], Schema = { ActivePollTimeout = TimeSpan.FromSeconds(1) }
        };
        using var sessions = new CassandraSessionFactory(config);
        var table = SensorTable();
        var manager = new CassandraSchemaManager(config, new CassandraKeyspaceResolver(config, null), sessions, [table]);

        var act = () => manager.RecreateTableAsync(session.Object, "tenant_a", table, CancellationToken.None);

        // It gets as far as waiting for the new table, which this server never lists.
        await act.Should().ThrowAsync<InfrastructureException>().WithMessage("*did not become ACTIVE*");
        sent[0].Should().StartWith("DROP");
        sent.Should().Contain(cql => cql.StartsWith("CREATE TABLE", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_clear_cancelled_after_the_drop_was_sent_still_creates_the_table()
    {
        using var cancel = new CancellationTokenSource();
        var sent = new List<string>();
        var session = new Mock<ISession>();
        session.Setup(s => s.ExecuteAsync(It.IsAny<IStatement>())).Returns((IStatement statement) =>
        {
            var cql = ((SimpleStatement)statement).QueryString;
            sent.Add(cql);
            if (cql.StartsWith("DROP", StringComparison.Ordinal))
                cancel.Cancel();
            // No rows: the table is not listed.
            return Task.FromResult(new RowSet());
        });
        var config = new CassandraDatabaseConfiguration
        {
            Flavor = CassandraFlavor.Keyspaces, ContactPoints = ["x"], Schema = { ActivePollTimeout = TimeSpan.FromMilliseconds(500) }
        };
        using var sessions = new CassandraSessionFactory(config);
        var table = SensorTable();
        var manager = new CassandraSchemaManager(config, new CassandraKeyspaceResolver(config, null), sessions, [table]);

        var act = () => manager.RecreateTableAsync(session.Object, "tenant_a", table, cancel.Token);

        // Not cancelled: it waits for the table, which this server never lists.
        await act.Should().ThrowAsync<InfrastructureException>().WithMessage("*did not become ACTIVE*");
        sent.Should().Contain(cql => cql.StartsWith("CREATE TABLE", StringComparison.Ordinal));
    }

    [Fact, Trait("Category", "Cassandra")]
    public async Task Clear_keeps_both_types_of_a_shared_table_working()
    {
        using var h = new Schema(cassandra, "bytlabs_clearshared");
        var first = Table<GrowingReading, SensorKey>();
        var second = Table<GrownReading, SensorKey>();
        var manager = h.Manager(first, second);
        await manager.EnsureTenantSchemaAsync("Test", CancellationToken.None);
        var one = h.Repository(first);
        var two = h.Repository(second);
        var key = new SensorKey(Guid.NewGuid(), "temp");
        var at = DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.ToUnixTimeSeconds() - 60);
        await one.AppendAsync(new GrowingReading(key.DeviceId, key.Channel, at, 1), CancellationToken.None);
        await two.AppendAsync(new GrownReading(key.DeviceId, key.Channel, at.AddSeconds(1), 2, 7), CancellationToken.None);

        await manager.ClearTenantAsync("Test", CancellationToken.None);

        (await two.LatestAsync(key, 10, at, CancellationToken.None)).Should().BeEmpty();
        var plain = new GrowingReading(key.DeviceId, key.Channel, at.AddSeconds(2), 3);
        var levelled = new GrownReading(key.DeviceId, key.Channel, at.AddSeconds(3), 4, 8);
        await one.AppendAsync(plain, CancellationToken.None);
        await two.AppendAsync(levelled, CancellationToken.None);
        (await one.LatestAsync(key, 10, at, CancellationToken.None)).Should().Contain(plain).And.HaveCount(2);
        (await two.LatestAsync(key, 10, at, CancellationToken.None)).Should().Contain(levelled).And.HaveCount(2);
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
    public async Task A_key_column_the_type_no_longer_has_throws_and_names_it()
    {
        using var h = new Schema(cassandra, "bytlabs_extrakey");
        await h.EnsureAsync(Table<SensorReading, SensorKey>(b => b.Discriminator(p => p.Sequence)));
        var before = await h.ColumnsAsync();

        var act = () => h.EnsureAsync(Table<GrownReading, SensorKey>());

        await act.Should().ThrowAsync<InfrastructureException>().WithMessage("*'sequence'*");
        (await h.ColumnsAsync()).Should().BeEquivalentTo(before).And.NotContain("level int");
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
        var session = await h.SessionAsync();

        var same = () => manager.AddColumnAsync(session, h.Keyspace, "growing", new TimeSeriesColumn("level", "int", false), CancellationToken.None);
        var other = () => manager.AddColumnAsync(session, h.Keyspace, "growing", new TimeSeriesColumn("level", "text", false), CancellationToken.None);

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

    [Fact]
    public async Task Schema_statements_of_two_tenants_go_one_at_a_time()
    {
        var running = 0;
        var most = 0;
        var sent = 0;
        var session = new Mock<ISession>();
        session.Setup(s => s.ExecuteAsync(It.IsAny<IStatement>())).Returns(async () =>
        {
            most = Math.Max(most, Interlocked.Increment(ref running));
            await Task.Delay(50);
            Interlocked.Decrement(ref running);
            Interlocked.Increment(ref sent);
            return new RowSet();
        });
        var config = new CassandraDatabaseConfiguration { ContactPoints = ["x"] };
        using var sessions = new CassandraSessionFactory(config);
        var manager = new CassandraSchemaManager(config, new CassandraKeyspaceResolver(config, null), sessions, []);
        var column = new TimeSeriesColumn("level", "int", false);

        await Task.WhenAll(new[] { "tenant_a", "tenant_b" }.Select(keyspace =>
            manager.AddColumnAsync(session.Object, keyspace, "growing", column, CancellationToken.None)));

        sent.Should().Be(2);
        most.Should().Be(1);
    }

    [Fact]
    public async Task A_schema_statement_is_not_bound_by_the_request_timeout()
    {
        var statements = new List<IStatement>();
        var session = new Mock<ISession>();
        session.Setup(s => s.ExecuteAsync(It.IsAny<IStatement>())).Returns(async (IStatement statement) =>
        {
            statements.Add(statement);
            await Task.Delay(300);
            return new RowSet();
        });
        var config = new CassandraDatabaseConfiguration { ContactPoints = ["x"], RequestTimeout = TimeSpan.FromMilliseconds(20) };
        using var sessions = new CassandraSessionFactory(config);
        var manager = new CassandraSchemaManager(config, new CassandraKeyspaceResolver(config, null), sessions, []);

        await manager.AddColumnAsync(session.Object, "tenant_a", "growing", new TimeSeriesColumn("level", "int", false), CancellationToken.None);

        statements.Should().ContainSingle();
    }

    [Fact]
    public async Task A_schema_statement_without_an_answer_ends_at_the_poll_timeout()
    {
        var session = new Mock<ISession>();
        session.Setup(s => s.ExecuteAsync(It.IsAny<IStatement>())).Returns(new TaskCompletionSource<RowSet>().Task);
        var config = new CassandraDatabaseConfiguration { ContactPoints = ["x"], Schema = { ActivePollTimeout = TimeSpan.FromMilliseconds(100) } };
        using var sessions = new CassandraSessionFactory(config);
        var manager = new CassandraSchemaManager(config, new CassandraKeyspaceResolver(config, null), sessions, []);

        var act = () => manager.AddColumnAsync(session.Object, "tenant_a", "growing", new TimeSeriesColumn("level", "int", false), CancellationToken.None);

        await act.Should().ThrowAsync<TimeoutException>();
    }

    [Fact]
    public async Task A_refused_alter_waits_for_the_column_another_process_is_adding()
    {
        var alter = new Alter(refusals: 1) { AddedAfterLooks = 3 };

        await alter.RunAsync(lookLimit: TimeSpan.FromMinutes(1));

        alter.Sent.Should().Be(1);
        alter.Looks.Should().Be(3);
    }

    [Theory]
    [InlineData(0)]
    // The status can still read ACTIVE for a moment after another ALTER was taken.
    [InlineData(2)]
    public async Task A_refused_alter_of_a_busy_table_is_sent_again_when_it_is_active(int staleActiveReads)
    {
        var alter = new Alter(refusals: 1) { BusyAfterReads = staleActiveReads };

        await alter.RunAsync(lookLimit: TimeSpan.FromMinutes(1));

        alter.Sent.Should().Be(2);
        alter.Waits.Should().Be(1);
    }

    [Theory, MemberData(nameof(UnansweredReads))]
    public async Task A_look_for_a_column_without_an_answer_is_not_the_end_of_the_wait(Exception unanswered)
    {
        var alter = new Alter(refusals: 1) { AddedAfterLooks = 3, UnansweredLooks = 2, Unanswered = unanswered };

        // Not even past the look limit: nobody could say that the table is ACTIVE without the column.
        await alter.RunAsync(lookLimit: TimeSpan.Zero);

        alter.Sent.Should().Be(1);
        alter.Looks.Should().Be(3);
    }

    [Fact]
    public async Task A_refused_alter_whose_column_cannot_be_looked_for_surfaces_at_the_time_limit()
    {
        var alter = new Alter(refusals: 1) { UnansweredLooks = int.MaxValue, Unanswered = new TimeoutException() };

        var act = () => alter.RunAsync(lookLimit: TimeSpan.Zero, limit: TimeSpan.FromMilliseconds(30));

        await act.Should().ThrowAsync<InvalidQueryException>().WithMessage("refused");
        alter.Looks.Should().BeGreaterThan(1);
    }

    [Fact]
    public async Task A_refused_alter_of_an_active_table_without_the_column_surfaces()
    {
        var alter = new Alter(refusals: 1);

        var act = () => alter.RunAsync(lookLimit: TimeSpan.FromMilliseconds(20));

        await act.Should().ThrowAsync<InvalidQueryException>().WithMessage("refused");
        alter.Sent.Should().Be(1);
        alter.Looks.Should().BeGreaterThan(1);
    }

    [Fact]
    public async Task A_table_still_busy_at_the_time_limit_surfaces_the_refusal()
    {
        var alter = new Alter(refusals: int.MaxValue) { BusyAfterReads = 0 };

        var act = () => alter.RunAsync(lookLimit: TimeSpan.FromMinutes(1), limit: TimeSpan.Zero);

        await act.Should().ThrowAsync<InvalidQueryException>();
        alter.Sent.Should().Be(1);
    }

    [Fact]
    public async Task A_wait_for_a_busy_table_that_times_out_keeps_the_refusal_as_its_cause()
    {
        var alter = new Alter(refusals: 1)
        {
            BusyAfterReads = 0,
            WaitFailure = new InfrastructureException("not ACTIVE in time"),
        };

        var act = () => alter.RunAsync(lookLimit: TimeSpan.FromMinutes(1));

        (await act.Should().ThrowAsync<InfrastructureException>().WithMessage("not ACTIVE in time"))
            .WithInnerException<InvalidQueryException>().WithMessage("refused");
        alter.Sent.Should().Be(1);
    }

    /// <summary>A faked <c>ALTER TABLE</c> and what the server shows around it.</summary>
    private sealed class Alter(int refusals)
    {
        private int _statusReads;

        /// <summary>The column is listed from this look on; never when zero.</summary>
        public int AddedAfterLooks { get; init; }

        /// <summary>How many of the first looks end with <see cref="Unanswered"/>.</summary>
        public int UnansweredLooks { get; init; }

        public Exception? Unanswered { get; init; }

        /// <summary>The table reads busy after this many ACTIVE reads, until waited for; never when <c>null</c>.</summary>
        public int? BusyAfterReads { get; init; }

        /// <summary>What waiting for the busy table ends with; it succeeds when <c>null</c>.</summary>
        public Exception? WaitFailure { get; init; }

        public int Sent { get; private set; }

        public int Looks { get; private set; }

        public int Waits { get; private set; }

        public Task RunAsync(TimeSpan lookLimit, TimeSpan? limit = null)
            => CassandraSchemaManager.AlterUntilAddedAsync(
                () => ++Sent <= refusals ? Task.FromException(new InvalidQueryException("refused")) : Task.CompletedTask,
                () => ++Looks <= UnansweredLooks
                    ? Task.FromException<bool>(Unanswered!)
                    : Task.FromResult(Looks >= AddedAfterLooks && AddedAfterLooks > 0),
                () => Task.FromResult(Waits > 0 || BusyAfterReads is not { } reads || _statusReads++ < reads),
                () =>
                {
                    Waits++;
                    return WaitFailure == null ? Task.CompletedTask : Task.FromException(WaitFailure);
                },
                limit ?? TimeSpan.FromMinutes(1), lookLimit, TimeSpan.FromMilliseconds(1), CancellationToken.None);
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

    /// <summary>Two tables on a source with two tenants.</summary>
    private sealed class Clearing : IDisposable
    {
        private static readonly DateTimeOffset At = new(2026, 4, 1, 0, 0, 0, TimeSpan.Zero);
        private static readonly Guid Device = Guid.NewGuid();

        private readonly CassandraDatabaseConfiguration _config;
        private readonly CassandraSessionFactory _sessions;
        private readonly TestTenants _current = new("Test");
        private readonly CassandraTimeSeriesRepository<SensorReading, SensorKey> _one;
        private readonly CassandraTimeSeriesRepository<GrowingReading, SensorKey> _two;

        public Clearing(CassandraFixture cassandra, string prefix)
        {
            _config = cassandra.Config(prefix, "Test", "Other");
            _sessions = new CassandraSessionFactory(_config);
            var one = new TimeSeriesTableMap<SensorReading, SensorKey>(
                new TimeSeriesOptionsBuilder<SensorReading, SensorKey>().Table("c_one").Build());
            var two = new TimeSeriesTableMap<GrowingReading, SensorKey>(
                new TimeSeriesOptionsBuilder<GrowingReading, SensorKey>().Table("c_two").Build());
            Manager = new CassandraSchemaManager(_config, new CassandraKeyspaceResolver(_config, null), _sessions, [one, two]);
            var statements = new PreparedStatementCache(_sessions);
            var resolver = new CassandraKeyspaceResolver(_config, _current);
            _one = new(_sessions, statements, resolver, one, one.Options, _config);
            _two = new(_sessions, statements, resolver, two, two.Options, _config);
        }

        public CassandraSchemaManager Manager { get; }

        public string Keyspace(string tenant) => new CassandraKeyspaceResolver(_config, null).ResolveFor(tenant);

        public Task<RowSet> ExecuteAsync(string cql) => _sessions.ExecuteAsync(new SimpleStatement(cql), CancellationToken.None);

        public async Task WriteAsync(string tenant)
        {
            _current.Current = tenant;
            await _one.AppendAsync(new SensorReading(Device, "temp", At, 1), CancellationToken.None);
            await _two.AppendAsync(new GrowingReading(Device, "temp", At, 2), CancellationToken.None);
        }

        public async Task<long[]> CountsAsync(string tenant)
        {
            var counts = new List<long>();
            foreach (var table in new[] { "c_one", "c_two" })
                counts.Add((await ExecuteAsync($"SELECT COUNT(*) FROM {Keyspace(tenant)}.{table}")).Single().GetValue<long>(0));
            return counts.ToArray();
        }

        public void Dispose() => _sessions.Dispose();
    }

    /// <summary>One tenant keyspace with its own session, as one process would have.</summary>
    private sealed class Schema(CassandraFixture cassandra, string prefix) : IDisposable
    {
        private readonly CassandraDatabaseConfiguration _config = cassandra.Config(prefix, "Test");
        private CassandraSessionFactory? _sessions;

        private CassandraSessionFactory Sessions => _sessions ??= new CassandraSessionFactory(_config);

        public Task<ISession> SessionAsync() => Sessions.GetSessionAsync(CancellationToken.None);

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
            var rows = await (await SessionAsync()).ExecuteAsync(new SimpleStatement(
                "SELECT column_name, type FROM system_schema.columns WHERE keyspace_name = ? AND table_name = ?", Keyspace, "growing"));
            return rows.Select(r => $"{r.GetValue<string>("column_name")} {r.GetValue<string>("type")}").ToList();
        }

        public void Dispose() => _sessions?.Dispose();
    }
}
