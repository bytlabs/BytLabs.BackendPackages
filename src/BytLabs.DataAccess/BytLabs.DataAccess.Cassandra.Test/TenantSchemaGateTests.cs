using System.Runtime.CompilerServices;
using BytLabs.Application.DataAccess.TimeSeries;
using BytLabs.DataAccess.Cassandra.Configuration;
using BytLabs.DataAccess.Cassandra.Schema;
using BytLabs.DataAccess.Cassandra.Session;
using BytLabs.DataAccess.Cassandra.Tenancy;
using BytLabs.DataAccess.Cassandra.Test.Model;
using BytLabs.DataAccess.Cassandra.TimeSeries;
using BytLabs.Multitenancy;
using Cassandra;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Moq;

namespace BytLabs.DataAccess.Cassandra.Test;

[Collection("cassandra")]
public class TenantSchemaGateTests(CassandraFixture cassandra)
{
    private const string Tenant = "acme";

    private CassandraDatabaseConfiguration Config(string prefix, bool createOnFirstUse = true)
    {
        var config = cassandra.Config(prefix);
        config.AllowUnlistedTenants = true;
        config.Schema.CreateOnFirstUse = createOnFirstUse;
        return config;
    }

    private static ServiceProvider Provider(CassandraDatabaseConfiguration config)
    {
        var services = new ServiceCollection();
        services.AddFakeLogging();
        services.AddSingleton<ITenantIdProvider>(new TestTenants(Tenant));
        services.AddDataAccess()
            .AddCassandra("Telemetry", config)
                .WithTimeSeries<SensorReading, SensorKey>(t => t.Table("sensor_readings"));
        return services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true });
    }

    private static async Task<T> UseAsync<T>(IServiceProvider provider, Func<ITimeSeriesRepository<SensorReading, SensorKey>, Task<T>> use)
    {
        using var scope = provider.CreateScope();
        return await use(scope.ServiceProvider.GetRequiredService<ITimeSeriesRepository<SensorReading, SensorKey>>());
    }

    private static Task<bool> WriteAsync(IServiceProvider provider, Guid deviceId, DateTimeOffset at)
        => UseAsync(provider, async repository =>
        {
            await repository.AppendAsync(new SensorReading(deviceId, "temp", at, 20), CancellationToken.None);
            return true;
        });

    private static Task<IReadOnlyList<SensorReading>> LatestAsync(IServiceProvider provider, Guid deviceId)
        => UseAsync(provider, repository => repository.LatestAsync(new SensorKey(deviceId, "temp"), 100, null, CancellationToken.None));

    private static async Task<bool> KeyspaceExistsAsync(IServiceProvider provider, CassandraDatabaseConfiguration config)
    {
        var rows = await provider.GetRequiredKeyedService<CassandraSessionFactory>("Telemetry").ExecuteAsync(new SimpleStatement(
            "SELECT keyspace_name FROM system_schema.keyspaces WHERE keyspace_name = ?",
            new CassandraKeyspaceResolver(config, null).ResolveFor(Tenant)), CancellationToken.None);
        return rows.Any();
    }

    [Fact, Trait("Category", "Cassandra")]
    public async Task First_write_of_a_new_tenant_makes_its_schema()
    {
        var config = Config("gate_write");
        using var provider = Provider(config);
        var deviceId = Guid.NewGuid();

        await WriteAsync(provider, deviceId, DateTimeOffset.UtcNow);

        (await LatestAsync(provider, deviceId)).Should().ContainSingle();
    }

    [Fact, Trait("Category", "Cassandra")]
    public async Task First_batch_of_a_new_tenant_makes_its_schema()
    {
        var config = Config("gate_batch");
        using var provider = Provider(config);
        var deviceId = Guid.NewGuid();

        await UseAsync(provider, async repository =>
        {
            await repository.AppendBatchAsync([new SensorReading(deviceId, "temp", DateTimeOffset.UtcNow, 20)], CancellationToken.None);
            return true;
        });

        (await LatestAsync(provider, deviceId)).Should().ContainSingle();
    }

    [Fact, Trait("Category", "Cassandra")]
    public async Task First_read_of_a_new_tenant_returns_nothing()
    {
        var config = Config("gate_read");
        using var provider = Provider(config);
        var now = DateTimeOffset.UtcNow;

        var page = await UseAsync(provider, repository => repository.QueryRangeAsync(
            new SensorKey(Guid.NewGuid(), "temp"), new TimeSeriesQuery(now.AddDays(-1), now), CancellationToken.None));

        page.Items.Should().BeEmpty();
        (await KeyspaceExistsAsync(provider, config)).Should().BeTrue();
    }

    [Fact, Trait("Category", "Cassandra")]
    public async Task First_delete_of_a_new_tenant_makes_its_schema()
    {
        var config = Config("gate_delete");
        using var provider = Provider(config);
        var now = DateTimeOffset.UtcNow;

        await UseAsync(provider, async repository =>
        {
            await repository.DeleteRangeAsync(new SensorKey(Guid.NewGuid(), "temp"), now.AddDays(-1), now, CancellationToken.None);
            return true;
        });

        (await KeyspaceExistsAsync(provider, config)).Should().BeTrue();
    }

    [Fact, Trait("Category", "Cassandra")]
    public async Task A_batch_with_nothing_to_write_makes_no_keyspace()
    {
        var config = Config("gate_nothing");
        using var provider = Provider(config);
        var expired = new SensorReading(Guid.NewGuid(), "temp", DateTimeOffset.UtcNow, 20);

        await UseAsync(provider, async repository =>
        {
            await repository.AppendBatchAsync([], CancellationToken.None);
            await repository.AppendBatchAsync([expired], _ => DateTimeOffset.UtcNow.AddMinutes(-1), CancellationToken.None);
            await repository.AppendAsync(expired, DateTimeOffset.UtcNow.AddMinutes(-1), CancellationToken.None);
            return true;
        });

        (await KeyspaceExistsAsync(provider, config)).Should().BeFalse();
    }

    [Fact, Trait("Category", "Cassandra")]
    public async Task Two_first_uses_at_once_both_succeed()
    {
        var config = Config("gate_atonce");
        using var provider = Provider(config);
        var deviceId = Guid.NewGuid();
        var start = DateTimeOffset.UtcNow.AddMinutes(-1);

        await Task.WhenAll(Enumerable.Range(0, 20).Select(i => Task.Run(() => WriteAsync(provider, deviceId, start.AddMilliseconds(i)))));

        (await LatestAsync(provider, deviceId)).Should().HaveCount(20);
    }

    [Fact, Trait("Category", "Cassandra")]
    public async Task A_failed_creation_is_tried_again()
    {
        using var relay = new TcpRelay(cassandra.ContactPoint, cassandra.Port);
        var config = Config("gate_retry");
        config.ContactPoints = ["127.0.0.1"];
        config.Port = relay.Port;
        config.ReconnectDelay = TimeSpan.FromMilliseconds(100);
        using var provider = Provider(config);
        var deviceId = Guid.NewGuid();

        // The relay is closed: the schema cannot be made.
        var first = () => WriteAsync(provider, deviceId, DateTimeOffset.UtcNow);
        await first.Should().ThrowAsync<Exception>();

        relay.Start();
        await Task.Delay(TimeSpan.FromMilliseconds(500));
        await WriteAsync(provider, deviceId, DateTimeOffset.UtcNow);

        (await LatestAsync(provider, deviceId)).Should().ContainSingle();
    }

    [Fact, Trait("Category", "Cassandra")]
    public async Task Off_by_default()
    {
        new CassandraSchemaConfiguration().CreateOnFirstUse.Should().BeFalse();
        var config = Config("gate_off", createOnFirstUse: false);
        using var provider = Provider(config);

        var write = () => WriteAsync(provider, Guid.NewGuid(), DateTimeOffset.UtcNow);

        await write.Should().ThrowAsync<InvalidQueryException>();
        (await KeyspaceExistsAsync(provider, config)).Should().BeFalse();
    }

    [Fact]
    public async Task A_cancelled_caller_stops_waiting_and_the_others_go_on()
    {
        var creation = new TaskCompletionSource();
        var schema = new Mock<ICassandraSchemaManager>();
        schema.Setup(s => s.EnsureTenantSchemaAsync(Tenant, CancellationToken.None)).Returns(creation.Task);
        var gate = new TenantSchemaGate(schema.Object);
        using var cancel = new CancellationTokenSource();

        var cancelled = gate.EnsureAsync(Tenant, cancel.Token);
        var other = gate.EnsureAsync(Tenant, CancellationToken.None);
        await cancel.CancelAsync();

        await FluentActions.Awaiting(() => cancelled).Should().ThrowAsync<OperationCanceledException>();
        other.IsCompleted.Should().BeFalse();
        creation.SetResult();
        await other;
        await gate.EnsureAsync(Tenant, CancellationToken.None);
        schema.Verify(s => s.EnsureTenantSchemaAsync(Tenant, CancellationToken.None), Times.Once);
    }

    [Fact]
    public async Task The_later_error_of_a_creation_everyone_stopped_waiting_for_is_observed()
    {
        var unobserved = 0;
        void Count(object? sender, UnobservedTaskExceptionEventArgs e)
        {
            if (e.Exception.InnerExceptions.Any(x => x.Message == "no schema, too late"))
                Interlocked.Increment(ref unobserved);
        }

        TaskScheduler.UnobservedTaskException += Count;
        try
        {
            await AbandonAsync();
            for (var i = 0; i < 3; i++)
            {
                GC.Collect();
                GC.WaitForPendingFinalizers();
            }
        }
        finally
        {
            TaskScheduler.UnobservedTaskException -= Count;
        }

        unobserved.Should().Be(0);
    }

    // Its own method, so nothing keeps the abandoned creation alive.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async Task AbandonAsync()
    {
        var creation = new TaskCompletionSource();
        var schema = new Mock<ICassandraSchemaManager>();
        schema.Setup(s => s.EnsureTenantSchemaAsync(Tenant, CancellationToken.None)).Returns(creation.Task);
        using var cancel = new CancellationTokenSource();
        var cancelled = new TenantSchemaGate(schema.Object).EnsureAsync(Tenant, cancel.Token);
        await cancel.CancelAsync();
        await FluentActions.Awaiting(() => cancelled).Should().ThrowAsync<OperationCanceledException>();
        creation.SetException(new InvalidOperationException("no schema, too late"));
    }

    [Fact]
    public async Task A_cancelled_read_makes_no_schema()
    {
        var schema = new Mock<ICassandraSchemaManager>();
        var config = new CassandraDatabaseConfiguration { ContactPoints = ["x"], Tenants = [new() { TenantId = Tenant }] };
        using var sessions = new CassandraSessionFactory(config);
        var map = new TimeSeriesTableMap<SensorReading, SensorKey>(new TimeSeriesOptionsBuilder<SensorReading, SensorKey>().Table("t").Build());
        var repository = new CassandraTimeSeriesRepository<SensorReading, SensorKey>(sessions, new PreparedStatementCache(sessions),
            new CassandraKeyspaceResolver(config, new TestTenants(Tenant)), map, map.Options, config, schemaGate: new TenantSchemaGate(schema.Object));
        var key = new SensorKey(Guid.NewGuid(), "temp");
        var now = DateTimeOffset.UtcNow;
        var cancelled = new CancellationToken(canceled: true);

        var query = () => repository.QueryRangeAsync(key, new TimeSeriesQuery(now.AddDays(-1), now), cancelled);
        var latest = () => repository.LatestAsync(key, 1, null, cancelled);

        await query.Should().ThrowAsync<OperationCanceledException>();
        await latest.Should().ThrowAsync<OperationCanceledException>();
        schema.VerifyNoOtherCalls();
    }
}
