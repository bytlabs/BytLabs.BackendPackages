using BytLabs.Application;
using BytLabs.Application.CQS.Commands;
using BytLabs.Application.DataAccess;
using BytLabs.Application.DataAccess.TimeSeries;
using BytLabs.Application.UserContext;
using BytLabs.DataAccess.Cassandra.Configuration;
using BytLabs.DataAccess.Cassandra.Schema;
using BytLabs.DataAccess.Cassandra.Test.Model;
using BytLabs.DataAccess.Cassandra.TimeSeries;
using BytLabs.DataAccess.EntityFramework;
using BytLabs.DataAccess.UnitOfWork;
using BytLabs.Infrastructure.Exceptions;
using BytLabs.Multitenancy;
using BytLabs.Multitenancy.Resolvers;
using Cassandra;
using FluentAssertions;
using MediatR;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Moq;

namespace BytLabs.DataAccess.Cassandra.Test;

[Collection("cassandra")]
public class MixedSourceTests(CassandraFixture cassandra) : IDisposable
{
    private const string Tenant = "Test";
    private readonly SqliteConnection _sqlite = OpenSqlite();

    public record RegisterDeviceWithReading(Guid DeviceId, DateTimeOffset At) : ICommand;

    public class RegisterDeviceWithReadingHandler(
        IRepository<DeviceAggregate, Guid> devices,
        ITimeSeriesRepository<SensorReading, SensorKey> readings) : ICommandHandler<RegisterDeviceWithReading>
    {
        public async Task Handle(RegisterDeviceWithReading request, CancellationToken cancellationToken)
        {
            await readings.AppendAsync(new SensorReading(request.DeviceId, "temp", request.At, 20), cancellationToken);
            await devices.InsertAsync(new DeviceAggregate(request.DeviceId, "truck-1"), cancellationToken);
            throw new InvalidOperationException("boom");
        }
    }

    private IConfiguration Configuration(string prefix, bool createIfMissing = false) => new ConfigurationBuilder()
        .AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["EfDatabaseConfiguration:Tenants:0:TenantId"] = Tenant,
            ["EfDatabaseConfiguration:Tenants:0:ConnectionString"] = _sqlite.ConnectionString,
            ["DataSources:Telemetry:ContactPoints:0"] = cassandra.ContactPoint,
            ["DataSources:Telemetry:Port"] = cassandra.Port.ToString(),
            ["DataSources:Telemetry:LocalDatacenter"] = cassandra.LocalDatacenter,
            ["DataSources:Telemetry:Consistency"] = "LocalOne",
            ["DataSources:Telemetry:KeyspacePrefix"] = prefix,
            ["DataSources:Telemetry:Tenants:0:TenantId"] = Tenant,
            ["DataSources:Telemetry:Schema:CreateIfMissing"] = createIfMissing ? "true" : "false",
        }).Build();

    private IServiceCollection Services(IConfiguration configuration)
    {
        var services = new ServiceCollection();
        services.AddFakeLogging();
        services.AddMultitenancy().AddResolver<ITenantIdResolver>(_ => new ValueTenantIdResolver(new TenantId(Tenant)));
        services.AddCQS([typeof(MixedSourceTests).Assembly], _ => { });
        var user = new Mock<IUserContextProvider>();
        user.Setup(x => x.GetUserId()).Returns("test-user");
        services.AddSingleton(user.Object);

        services.AddDataAccess(configuration)
            .AddEntityFramework<SqliteDbContext>("Primary", (o, _) => o.UseSqlite(_sqlite), "EfDatabaseConfiguration")
                .WithRepository<DeviceAggregate, Guid>()
            .AddCassandra("Telemetry")
                .WithTimeSeries<SensorReading, SensorKey>(t => t
                    .Table("sensor_readings")
                    .Bucket(TimeBucket.Day)
                    .Ttl(TimeSpan.FromDays(180)));
        return services;
    }

    [Fact, Trait("Category", "Cassandra")]
    public void Fluent_registration_resolves_repositories_for_both_sources()
    {
        using var provider = Services(Configuration("bytlabs_mixed")).BuildServiceProvider();
        using var scope = provider.CreateScope();

        scope.ServiceProvider.GetRequiredService<IRepository<DeviceAggregate, Guid>>().Should().NotBeNull();
        scope.ServiceProvider.GetRequiredService<ITimeSeriesRepository<SensorReading, SensorKey>>()
            .Should().BeOfType<CassandraTimeSeriesRepository<SensorReading, SensorKey>>();
        scope.ServiceProvider.GetRequiredService<IUnitOfWork>().Should().BeOfType<CompositeUnitOfWork>();
        scope.ServiceProvider.GetRequiredService<DbContext>().Should().BeOfType<SqliteDbContext>("one EF source keeps the un-keyed alias");
        provider.GetRequiredService<ICassandraSchemaManager>().Should().NotBeNull("one Cassandra source keeps the un-keyed alias");
    }

    [Fact, Trait("Category", "Cassandra")]
    public async Task Failing_command_rolls_back_primary_keeps_telemetry_and_surfaces_original_error()
    {
        using var provider = Services(Configuration("bytlabs_mixed")).BuildServiceProvider();
        await provider.GetRequiredKeyedService<ICassandraSchemaManager>("Telemetry").EnsureAllTenantsAsync(CancellationToken.None);
        using (var scope = provider.CreateScope())
            scope.ServiceProvider.GetRequiredService<SqliteDbContext>().Database.EnsureCreated();

        var deviceId = Guid.NewGuid();
        var at = TimeSeriesTableMap<SensorReading, SensorKey>.NormalizeTimestamp(DateTimeOffset.UtcNow);
        using (var scope = provider.CreateScope())
        {
            var send = () => scope.ServiceProvider.GetRequiredService<IMediator>().Send(new RegisterDeviceWithReading(deviceId, at));
            await send.Should().ThrowAsync<InvalidOperationException>().WithMessage("boom");
        }

        using (var scope = provider.CreateScope())
        {
            (await scope.ServiceProvider.GetRequiredService<IRepository<DeviceAggregate, Guid>>().FindByIdAsync(deviceId, CancellationToken.None))
                .Should().BeNull("the transactional source rolled back");
            var latest = await scope.ServiceProvider.GetRequiredService<ITimeSeriesRepository<SensorReading, SensorKey>>()
                .LatestAsync(new SensorKey(deviceId, "temp"), 1, null, CancellationToken.None);
            latest.Should().ContainSingle().Which.Timestamp.Should().Be(at, "Cassandra writes are not rolled back");
        }
    }

    [Fact]
    public void Two_Cassandra_sources_each_start_their_connection()
    {
        var services = new ServiceCollection();
        services.AddFakeLogging();
        var builder = services.AddDataAccess();
        builder.AddCassandra("Telemetry", new CassandraDatabaseConfiguration { ContactPoints = ["x"] });
        builder.AddCassandra("Audit", new CassandraDatabaseConfiguration { ContactPoints = ["x"] });
        using var provider = services.BuildServiceProvider();

        provider.GetServices<IHostedService>().OfType<Session.CassandraConnectionStarter>().Should().HaveCount(2);
    }

    [Fact]
    public void AddCassandra_with_UseTransactions_true_throws()
        => FluentActions.Invoking(() => new ServiceCollection().AddDataAccess()
                .AddCassandra("Telemetry", new CassandraDatabaseConfiguration { UseTransactions = true, ContactPoints = ["x"] }))
            .Should().Throw<InfrastructureException>().WithMessage("*UseTransactions*");

    [Fact]
    public void AddCassandra_missing_section_throws()
        => FluentActions.Invoking(() => new ServiceCollection().AddDataAccess(new ConfigurationBuilder().Build()).AddCassandra("Telemetry"))
            .Should().Throw<InfrastructureException>().WithMessage("*DataSources:Telemetry*");

    [Fact]
    public void AddCassandra_with_AwsSigV4_fails_at_registration()
        => FluentActions.Invoking(() => new ServiceCollection().AddDataAccess().AddCassandra("Telemetry", new CassandraDatabaseConfiguration
            {
                ContactPoints = ["cassandra.eu-west-1.amazonaws.com"],
                Auth = { Mode = CassandraAuthMode.AwsSigV4 },
            }))
            .Should().Throw<NotSupportedException>();

    [Fact]
    public void AddCassandra_unlisted_tenants_without_a_prefix_fails_at_registration()
        => FluentActions.Invoking(() => new ServiceCollection().AddDataAccess()
                .AddCassandra("Telemetry", new CassandraDatabaseConfiguration { ContactPoints = ["x"], AllowUnlistedTenants = true }))
            .Should().Throw<InfrastructureException>().WithMessage("*KeyspacePrefix*AllowUnlistedTenants*");

    [Theory]
    [InlineData("ConnectTimeout", "00:00:00")]
    [InlineData("ConnectTimeout", "-00:00:01")]
    [InlineData("RequestTimeout", "00:00:00")]
    [InlineData("RequestTimeout", "-00:00:01")]
    [InlineData("ReconnectDelay", "00:00:00")]
    [InlineData("ReconnectDelay", "-00:00:01")]
    [InlineData("Schema:ActivePollTimeout", "00:00:00")]
    [InlineData("Schema:ActivePollTimeout", "-00:00:01")]
    [InlineData("Schema:ConnectionWait", "00:00:00")]
    [InlineData("Schema:ConnectionWait", "-00:00:01")]
    // More milliseconds than the driver can count.
    [InlineData("RequestTimeout", "25.00:00:00")]
    [InlineData("Schema:ConnectionWait", "25.00:00:00")]
    public void AddCassandra_with_a_time_limit_that_cannot_work_fails_at_registration(string setting, string value)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["DataSources:Telemetry:ContactPoints:0"] = "x",
            [$"DataSources:Telemetry:{setting}"] = value,
        }).Build();

        FluentActions.Invoking(() => new ServiceCollection().AddDataAccess(configuration).AddCassandra("Telemetry"))
            .Should().Throw<InfrastructureException>().WithMessage($"*{setting.Replace(':', '.')}*");
    }

    [Fact]
    public void WithTimeSeries_twice_for_same_point_throws()
        => FluentActions.Invoking(() => new ServiceCollection().AddDataAccess()
                .AddCassandra("Telemetry", new CassandraDatabaseConfiguration { ContactPoints = ["x"] })
                .WithTimeSeries<SensorReading, SensorKey>(t => t.Table("a"))
                .WithTimeSeries<SensorReading, SensorKey>(t => t.Table("b")))
            .Should().Throw<InfrastructureException>().WithMessage("*already bound*");

    [Fact]
    public void WithTimeSeries_mapping_errors_surface_at_registration()
        => FluentActions.Invoking(() => new ServiceCollection().AddDataAccess()
                .AddCassandra("Telemetry", new CassandraDatabaseConfiguration { ContactPoints = ["x"] })
                .WithTimeSeries<BadReading, SensorKey>(t => t.Table("bad")))
            .Should().Throw<InfrastructureException>().WithMessage("*Samples*");

    [Theory, Trait("Category", "Cassandra")]
    [InlineData("bytlabs_host", false)]
    // The service that starts the connect comes after the one that needs it.
    [InlineData("bytlabs_hostrev", true)]
    public async Task CreateIfMissing_creates_schema_on_host_start(string prefix, bool reversed)
    {
        var configuration = Configuration(prefix, createIfMissing: true);
        using var host = new HostBuilder()
            .ConfigureServices(services =>
            {
                var all = Services(configuration);
                var hosted = all.Where(d => d.ServiceType == typeof(IHostedService));
                foreach (var d in all.Where(d => d.ServiceType != typeof(IHostedService)).Concat(reversed ? hosted.Reverse() : hosted))
                    services.Add(d);
            })
            .Build();

        await host.StartAsync();
        try
        {
            var sessions = host.Services.GetRequiredKeyedService<Session.CassandraSessionFactory>("Telemetry");
            var rows = await sessions.ExecuteAsync(new SimpleStatement(
                "SELECT table_name FROM system_schema.tables WHERE keyspace_name = ?", $"{prefix}_test"), CancellationToken.None);
            rows.Select(r => r.GetValue<string>("table_name")).Should().Contain("sensor_readings");
        }
        finally
        {
            await host.StopAsync();
        }
    }

    private static SqliteConnection OpenSqlite()
    {
        var connection = new SqliteConnection("DataSource=:memory:");
        connection.Open();
        return connection;
    }

    public void Dispose() => _sqlite.Dispose();
}
