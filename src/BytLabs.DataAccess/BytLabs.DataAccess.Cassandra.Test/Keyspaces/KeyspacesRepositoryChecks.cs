using System.Security.Cryptography;
using BytLabs.DataAccess.Cassandra.Configuration;
using BytLabs.DataAccess.Cassandra.Schema;
using BytLabs.DataAccess.Cassandra.Session;
using BytLabs.DataAccess.Cassandra.Tenancy;
using BytLabs.DataAccess.Cassandra.Test.Model;
using BytLabs.DataAccess.Cassandra.TimeSeries;
using BytLabs.Domain.TimeSeries;
using Cassandra;
using FluentAssertions;

namespace BytLabs.DataAccess.Cassandra.Test.Keyspaces;

/// <summary>
/// One listed tenant with the keyspace <c>bytlabs_check_{6 hex}</c>, made by the package's own schema
/// manager and dropped at the end. Does nothing without settings: xUnit builds the fixture even when
/// every test is skipped.
/// </summary>
public sealed class KeyspacesRepositoryFixture : IAsyncLifetime
{
    private const string Tenant = "check";

    private readonly KeyspacesSettings? _settings = KeyspacesSettings.TryLoad();
    private CassandraDatabaseConfiguration? _config;
    private CassandraSessionFactory? _sessions;
    private bool _keyspaceRequested;

    public string Keyspace { get; } = "bytlabs_check_" + Convert.ToHexString(RandomNumberGenerator.GetBytes(3)).ToLowerInvariant();

    private CassandraDatabaseConfiguration Config
    {
        get
        {
            if (_config != null)
                return _config;

            _config = _settings!.ToConfig("bytlabs_check");
            _config.Tenants = [new CassandraTenantConfiguration { TenantId = Tenant, Keyspace = Keyspace }];
            _config.Schema.ActivePollTimeout = KeyspacesCheckFixture.SchemaLimit;
            return _config;
        }
    }

    private CassandraSessionFactory Sessions => _sessions ??= new CassandraSessionFactory(Config);

    /// <summary>Makes the tenant's keyspace and <paramref name="tables"/> through the schema manager.</summary>
    public Task EnsureSchemaAsync(params ITimeSeriesTableDefinition[] tables)
    {
        // Connected first: when the sign-in fails, there is no keyspace for the cleanup to drop.
        _ = Sessions.GetSession();
        _keyspaceRequested = true;
        return new CassandraSchemaManager(Config, new CassandraKeyspaceResolver(Config, null), Sessions, tables)
            .EnsureTenantSchemaAsync(Tenant, CancellationToken.None);
    }

    public CassandraTimeSeriesRepository<TPoint, TKey> Repository<TPoint, TKey>(TimeSeriesTableMap<TPoint, TKey> map)
        where TPoint : ITimeSeriesPoint<TKey>
        => new(Sessions, new PreparedStatementCache(Sessions), new CassandraKeyspaceResolver(Config, new TestTenants(Tenant)),
            map, map.Options, Config);

    /// <summary>Every message that is printed or thrown goes through here.</summary>
    public string Mask(string? text) => KeyspacesRedaction.Mask(text, _settings?.Username, _settings?.Password);

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        if (_sessions == null)
            return;

        try
        {
            if (_keyspaceRequested)
                await DropKeyspaceAsync(_sessions.GetSession());
        }
        catch (Exception e)
        {
            // No inner exception: a driver error can name the user or an ARN.
            throw new InvalidOperationException(
                Mask($"Cleanup of keyspace {Keyspace} failed (check it by hand): {e.GetType().Name}: {e.Message}"));
        }
        finally
        {
            _sessions.Dispose();
            _sessions = null;
        }
    }

    private async Task DropKeyspaceAsync(ISession session)
    {
        // Tried again on any driver error: a table still being created can hold the drop up.
        await KeyspacesCheckFixture.WaitAsync(
            async () =>
            {
                try
                {
                    await session.ExecuteAsync(new SimpleStatement($"DROP KEYSPACE IF EXISTS {Keyspace}"));
                    return null;
                }
                catch (DriverException e)
                {
                    return Mask(e.Message);
                }
            },
            error => error == null,
            KeyspacesCheckFixture.SchemaLimit,
            error => $"the drop of keyspace {Keyspace} to be taken. Last error: {error}");

        await KeyspacesCheckFixture.WaitAsync(
            async () => (await session.ExecuteAsync(new SimpleStatement(
                "SELECT keyspace_name FROM system_schema_mcs.keyspaces WHERE keyspace_name = ?", Keyspace))).Any(),
            exists => !exists,
            KeyspacesCheckFixture.SchemaLimit,
            _ => $"keyspace {Keyspace} to be gone");
    }
}

/// <summary>The package's own classes against real Amazon Keyspaces, run by hand with a log-in.</summary>
[Trait("Category", "Keyspaces")]
public sealed class KeyspacesRepositoryChecks(KeyspacesRepositoryFixture keyspaces)
    : IClassFixture<KeyspacesRepositoryFixture>
{
    [KeyspacesFact]
    public Task Schema_through_the_package() => Guarded(async () =>
    {
        var first = Table<GrowingReading>("t_grow");
        var second = Table<GrowingReading>("t_second");

        await keyspaces.EnsureSchemaAsync(first, second);
        // Again with no change.
        await keyspaces.EnsureSchemaAsync(first, second);

        var device = Guid.NewGuid();
        // Recent, because LatestAsync looks back 30 days at most; whole seconds read back unchanged.
        var at = DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.ToUnixTimeSeconds() - 60);
        await keyspaces.Repository(first).AppendAsync(new GrowingReading(device, "temp", at, 1.5), CancellationToken.None);

        var grown = Table<GrownReading>("t_grow");
        await keyspaces.EnsureSchemaAsync(grown, second);
        var repository = keyspaces.Repository(grown);
        await repository.AppendAsync(new GrownReading(device, "temp", at.AddSeconds(1), 2.5, 7), CancellationToken.None);

        var points = await repository.LatestAsync(new SensorKey(device, "temp"), 10, at, CancellationToken.None);
        points.Should().BeEquivalentTo(new[]
        {
            new GrownReading(device, "temp", at.AddSeconds(1), 2.5, 7),
            new GrownReading(device, "temp", at, 1.5, 0)
        });
    });

    private static TimeSeriesTableMap<TPoint, SensorKey> Table<TPoint>(string table)
        where TPoint : ITimeSeriesPoint<SensorKey>
        => new(new TimeSeriesOptionsBuilder<TPoint, SensorKey>().Table(table).Build());

    /// <summary>Runs a check so that whatever it throws reaches the console masked.</summary>
    private async Task Guarded(Func<Task> check)
    {
        try
        {
            await check();
        }
        catch (Exception e)
        {
            throw new InvalidOperationException(
                keyspaces.Mask($"The check failed: {e.GetType().Name}: {e.Message}\n{e.StackTrace}"));
        }
    }
}
