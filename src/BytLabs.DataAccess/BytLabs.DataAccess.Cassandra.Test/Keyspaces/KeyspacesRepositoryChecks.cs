using System.Diagnostics;
using System.Security.Cryptography;
using BytLabs.Application.DataAccess.TimeSeries;
using BytLabs.DataAccess.Cassandra.Configuration;
using BytLabs.DataAccess.Cassandra.Schema;
using BytLabs.DataAccess.Cassandra.Session;
using BytLabs.DataAccess.Cassandra.Tenancy;
using BytLabs.DataAccess.Cassandra.Test.Model;
using BytLabs.DataAccess.Cassandra.TimeSeries;
using BytLabs.Domain.TimeSeries;
using Cassandra;
using FluentAssertions;
using Xunit.Abstractions;

namespace BytLabs.DataAccess.Cassandra.Test.Keyspaces;

/// <summary>
/// One listed tenant with the keyspace <c>bytlabs_check_{6 hex}</c>, made by the package's own schema
/// manager and dropped at the end. Does nothing without settings: xUnit builds the fixture even when
/// every test is skipped. A check of an unlisted tenant makes and drops a keyspace of its own.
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

            _config = NewConfig();
            _config.Tenants = [new CassandraTenantConfiguration { TenantId = Tenant, Keyspace = Keyspace }];
            return _config;
        }
    }

    private CassandraDatabaseConfiguration NewConfig()
    {
        var config = _settings!.ToConfig("bytlabs_check");
        config.Schema.ActivePollTimeout = KeyspacesCheckFixture.SchemaLimit;
        return config;
    }

    /// <summary>
    /// A source that lists no tenant and takes unlisted ones. Its prefix keeps their keyspaces inside
    /// <c>bytlabs_check_</c>, which is all the log-in may touch.
    /// </summary>
    public CassandraDatabaseConfiguration UnlistedConfig()
    {
        var config = NewConfig();
        config.AllowUnlistedTenants = true;
        return config;
    }

    private CassandraSessionFactory Sessions => _sessions ??= new CassandraSessionFactory(Config);

    /// <summary>Set by <see cref="ConnectAsync"/>.</summary>
    public ISession Session { get; private set; } = null!;

    /// <summary>Connects, the first time only, and prints how long that took. Waits as long as schema work does.</summary>
    public async Task ConnectAsync(ITestOutputHelper output)
    {
        if (Session != null)
            return;

        var watch = Stopwatch.StartNew();
        Session = await Sessions.GetSessionForSchemaAsync(CancellationToken.None);
        output.WriteLine(Mask($"First connection: {watch.Elapsed.TotalSeconds:F1} s"));
    }

    /// <summary>Makes the tenant's keyspace and <paramref name="tables"/> through the schema manager.</summary>
    public async Task EnsureSchemaAsync(params ITimeSeriesTableDefinition[] tables)
    {
        _keyspaceRequested = true;
        await Manager(tables).EnsureTenantSchemaAsync(Tenant, CancellationToken.None);
    }

    /// <summary>Empties <paramref name="tables"/> of the tenant; the tenant's other tables are left alone.</summary>
    public Task ClearAsync(params ITimeSeriesTableDefinition[] tables)
        => Manager(tables).ClearTenantAsync(Tenant, CancellationToken.None);

    /// <summary>Makes an unlisted tenant's keyspace and <paramref name="tables"/>; the caller drops the keyspace.</summary>
    public Task EnsureSchemaAsync(CassandraDatabaseConfiguration config, string tenant, params ITimeSeriesTableDefinition[] tables)
        => Manager(config, tables).EnsureTenantSchemaAsync(tenant, CancellationToken.None);

    /// <summary>Drops a keyspace and waits until it is gone.</summary>
    public Task DropKeyspaceAsync(string keyspace) => KeyspacesSchema.DropKeyspaceAsync(Session, keyspace);

    private CassandraSchemaManager Manager(ITimeSeriesTableDefinition[] tables) => Manager(Config, tables);

    private CassandraSchemaManager Manager(CassandraDatabaseConfiguration config, ITimeSeriesTableDefinition[] tables)
        => new(config, new CassandraKeyspaceResolver(config, null), Sessions, tables);

    public CassandraTimeSeriesRepository<TPoint, TKey> Repository<TPoint, TKey>(TimeSeriesTableMap<TPoint, TKey> map)
        where TPoint : ITimeSeriesPoint<TKey>
        => Repository(map, Config, Tenant);

    public CassandraTimeSeriesRepository<TPoint, TKey> Repository<TPoint, TKey>(
        TimeSeriesTableMap<TPoint, TKey> map, CassandraDatabaseConfiguration config, string tenant)
        where TPoint : ITimeSeriesPoint<TKey>
        => new(Sessions, new PreparedStatementCache(Sessions), new CassandraKeyspaceResolver(config, new TestTenants(tenant)),
            map, map.Options, config);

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
                await DropKeyspaceAsync(Keyspace);
        }
        catch (Exception e)
        {
            // No inner exception: a driver error can name the user or an ARN.
            throw new InvalidOperationException(
                Mask($"Cleanup of keyspace {Keyspace} failed (check it by hand): {KeyspacesRedaction.Describe(e)}"));
        }
        finally
        {
            _sessions.Dispose();
            _sessions = null;
        }
    }
}

/// <summary>The package's own classes against real Amazon Keyspaces, run by hand with a log-in.</summary>
[Trait("Category", "Keyspaces")]
public sealed class KeyspacesRepositoryChecks(KeyspacesRepositoryFixture keyspaces, ITestOutputHelper output)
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

        // Two new properties: the second column is added right after the first.
        var grown = Table<TwiceGrownReading>("t_grow");
        await keyspaces.EnsureSchemaAsync(grown, second);
        var repository = keyspaces.Repository(grown);
        await repository.AppendAsync(new TwiceGrownReading(device, "temp", at.AddSeconds(1), 2.5, 7, "new"), CancellationToken.None);

        var points = await repository.LatestAsync(new SensorKey(device, "temp"), 10, at, CancellationToken.None);
        points.Should().BeEquivalentTo(new[]
        {
            new TwiceGrownReading(device, "temp", at.AddSeconds(1), 2.5, 7, "new"),
            new TwiceGrownReading(device, "temp", at, 1.5)
        });

        await TtlShouldBeOnAsync("t_grow", at);
    });

    [KeyspacesFact]
    public Task Expiry_per_row_through_the_package() => Guarded(async () =>
    {
        // A table the other check uses too; made here as well, so that the order does not matter.
        var table = Table<GrowingReading>("t_second");
        await keyspaces.EnsureSchemaAsync(table);
        var repository = keyspaces.Repository(table);

        var key = new SensorKey(Guid.NewGuid(), "temp");
        var now = DateTimeOffset.UtcNow;
        var at = DateTimeOffset.FromUnixTimeSeconds(now.ToUnixTimeSeconds() - 60);
        var short5 = new GrowingReading(key.DeviceId, key.Channel, at, 5);
        var hour = new GrowingReading(key.DeviceId, key.Channel, at.AddSeconds(1), 3600);
        var kept = new GrowingReading(key.DeviceId, key.Channel, at.AddSeconds(2), 0);
        var expiry = now.AddSeconds(5);

        await repository.AppendBatchAsync([short5, hour, kept],
            p => p.Reading == 0 ? null : p == short5 ? expiry : now.AddHours(1), CancellationToken.None);

        Task<IReadOnlyList<GrowingReading>> ReadAsync() => repository.LatestAsync(key, 10, at, CancellationToken.None);

        (await ReadAsync()).Should().BeEquivalentTo(new[] { short5, hour, kept });
        var ttls = await keyspaces.Session.ExecuteAsync(new SimpleStatement(
            $"SELECT ts, TTL(reading) FROM {keyspaces.Keyspace}.t_second WHERE device_id = ? AND channel = ? AND bucket = ?",
            key.DeviceId, key.Channel, TimeBucketMath.Floor(at, TimeBucket.Day)));
        foreach (var row in ttls)
            output.WriteLine(keyspaces.Mask($"ts {row.GetValue<DateTimeOffset>("ts"):O}: TTL {row.GetValue<int?>(1)?.ToString() ?? "none"}"));

        var deadline = expiry.AddSeconds(30);
        var points = await ReadAsync();
        while (points.Count > 2 && DateTimeOffset.UtcNow < deadline)
        {
            await Task.Delay(TimeSpan.FromSeconds(1));
            points = await ReadAsync();
        }

        output.WriteLine($"{points.Count} rows {(DateTimeOffset.UtcNow - expiry).TotalSeconds:F1} s after the 5 s expiry");
        points.Should().BeEquivalentTo(new[] { hour, kept });
    });

    [KeyspacesFact]
    public Task Delete_range_through_the_package() => Guarded(async () =>
    {
        var table = Table<GrowingReading>("t_delete");
        await keyspaces.EnsureSchemaAsync(table);
        var repository = keyspaces.Repository(table);

        // 2,500 rows a second apart in one bucket; the window holds 2,200 of them, 100 in and 200 from the end.
        var key = new SensorKey(Guid.NewGuid(), "temp");
        var day = TimeBucketMath.Floor(DateTimeOffset.UtcNow, TimeBucket.Day).AddDays(-1);
        var points = Enumerable.Range(0, 2500)
            .Select(i => new GrowingReading(key.DeviceId, key.Channel, day.AddSeconds(i), i))
            .ToList();
        await repository.AppendBatchAsync(points, CancellationToken.None);

        async Task<List<DateTimeOffset>> ReadAsync()
        {
            var times = new List<DateTimeOffset>();
            string? token = null;
            do
            {
                var page = await repository.QueryRangeAsync(key,
                    new TimeSeriesQuery(day, day.AddDays(1), PageSize: 5000, ContinuationToken: token, Order: TimeSeriesOrder.OldestFirst),
                    CancellationToken.None);
                times.AddRange(page.Items.Select(p => p.Timestamp));
                token = page.ContinuationToken;
            } while (token != null);

            return times;
        }

        (await ReadAsync()).Should().HaveCount(2500);

        var watch = Stopwatch.StartNew();
        await repository.DeleteRangeAsync(key, day.AddSeconds(100), day.AddSeconds(2300), CancellationToken.None);
        output.WriteLine($"Deleted in {watch.Elapsed.TotalSeconds:F1} s");

        var left = await ReadAsync();
        while (left.Count > 300 && watch.Elapsed < TimeSpan.FromMinutes(5))
        {
            await Task.Delay(TimeSpan.FromSeconds(5));
            left = await ReadAsync();
        }

        output.WriteLine($"{left.Count} rows left after {watch.Elapsed.TotalSeconds:F1} s");
        var expected = points.Where((_, i) => i is < 100 or >= 2300).Select(p => p.Timestamp).ToList();
        left.Should().Equal(expected);

        // Nothing more goes while the background delete settles.
        await Task.Delay(TimeSpan.FromSeconds(10));
        (await ReadAsync()).Should().Equal(expected);
    });

    [KeyspacesFact]
    public Task Clear_a_tenant_through_the_package() => Guarded(async () =>
    {
        // Only this check's table is registered with the manager that clears, by two types that share it.
        var table = Table<GrowingReading>("t_clear");
        var levels = Table<GrownReading>("t_clear");
        await keyspaces.EnsureSchemaAsync(table, levels);
        var repository = keyspaces.Repository(table);
        var levelled = keyspaces.Repository(levels);

        var key = new SensorKey(Guid.NewGuid(), "temp");
        var at = DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.ToUnixTimeSeconds() - 60);
        Task<IReadOnlyList<GrowingReading>> ReadAsync() => repository.LatestAsync(key, 10, at, CancellationToken.None);

        await repository.AppendAsync(new GrowingReading(key.DeviceId, key.Channel, at, 1), CancellationToken.None);
        await levelled.AppendAsync(new GrownReading(key.DeviceId, key.Channel, at.AddMilliseconds(500), 1, 7), CancellationToken.None);
        (await ReadAsync()).Should().HaveCount(2);

        var watch = Stopwatch.StartNew();
        await keyspaces.ClearAsync(table, levels);
        output.WriteLine($"Cleared in {watch.Elapsed.TotalSeconds:F1} s");

        (await ReadAsync()).Should().BeEmpty();

        // The same repositories, with the statements they prepared before the table was made again.
        var after = new GrowingReading(key.DeviceId, key.Channel, at.AddSeconds(1), 2);
        await repository.AppendAsync(after, CancellationToken.None);
        (await ReadAsync()).Should().Equal(after);
        var afterLevelled = new GrownReading(key.DeviceId, key.Channel, at.AddSeconds(2), 3, 8);
        await levelled.AppendAsync(afterLevelled, CancellationToken.None);
        (await levelled.LatestAsync(key, 10, at, CancellationToken.None))
            .Should().Contain(afterLevelled).And.HaveCount(2);
        await TtlShouldBeOnAsync("t_clear", at);
    });

    [KeyspacesFact]
    public Task Unlisted_tenant_through_the_package() => Guarded(async () =>
    {
        // The "-" is not allowed in a keyspace name, so the name carries the hash of the id.
        var tenant = Convert.ToHexString(RandomNumberGenerator.GetBytes(3)).ToLowerInvariant() + "-unlisted";
        var config = keyspaces.UnlistedConfig();
        var keyspace = CassandraKeyspaceNaming.ForUnlisted(config.KeyspacePrefix, tenant);
        // Checked before anything is made.
        keyspace.Should().MatchRegex("^bytlabs_check_[0-9a-f]{6}_unlisted_[0-9a-f]{16}$");
        output.WriteLine($"Keyspace {keyspace}");

        var table = Table<GrowingReading>("t_unlisted");
        await KeyspacesSchema.WithCleanupAsync(async () =>
        {
            await keyspaces.EnsureSchemaAsync(config, tenant, table);
            var repository = keyspaces.Repository(table, config, tenant);

            var key = new SensorKey(Guid.NewGuid(), "temp");
            var at = DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.ToUnixTimeSeconds() - 60);
            var point = new GrowingReading(key.DeviceId, key.Channel, at, 1.5);
            await repository.AppendAsync(point, CancellationToken.None);

            (await repository.LatestAsync(key, 10, at, CancellationToken.None)).Should().Equal(point);
            // In the keyspace with the hash, not only wherever the repository looks.
            var rows = await keyspaces.Session.ExecuteAsync(new SimpleStatement(
                $"SELECT reading FROM {keyspace}.t_unlisted WHERE device_id = ? AND channel = ? AND bucket = ?",
                key.DeviceId, key.Channel, TimeBucketMath.Floor(at, TimeBucket.Day)));
            rows.Single().GetValue<double>("reading").Should().Be(1.5);
        }, () => keyspaces.DropKeyspaceAsync(keyspace));
    });

    [KeyspacesFact]
    public Task Paging_through_the_package() => Guarded(async () =>
    {
        var table = Table<GrowingReading>("t_pages");
        await keyspaces.EnsureSchemaAsync(table);
        var repository = keyspaces.Repository(table);

        // 2,500 rows a second apart in one bucket.
        var key = new SensorKey(Guid.NewGuid(), "temp");
        var day = TimeBucketMath.Floor(DateTimeOffset.UtcNow, TimeBucket.Day).AddDays(-1);
        var points = Enumerable.Range(0, 2500)
            .Select(i => new GrowingReading(key.DeviceId, key.Channel, day.AddSeconds(i), i))
            .ToList();
        await repository.AppendBatchAsync(points, CancellationToken.None);

        foreach (var order in new[] { TimeSeriesOrder.OldestFirst, TimeSeriesOrder.NewestFirst })
        {
            var seen = new List<GrowingReading>();
            var pageSizes = new List<int>();
            string? token = null;
            var watch = Stopwatch.StartNew();
            TimeSeriesPage<GrowingReading> page;
            do
            {
                page = await repository.QueryRangeAsync(key,
                    new TimeSeriesQuery(day, day.AddDays(1), PageSize: 1000, ContinuationToken: token, Order: order),
                    CancellationToken.None);
                pageSizes.Add(page.Items.Count);
                seen.AddRange(page.Items);
                token = page.ContinuationToken;
                watch.Elapsed.Should().BeLessThan(TimeSpan.FromMinutes(2), "paging must end; pages so far: {0}", string.Join(", ", pageSizes));
            } while (page.HasMore);

            output.WriteLine($"{order}: pages of {string.Join(", ", pageSizes)} in {watch.Elapsed.TotalSeconds:F1} s");
            pageSizes.Should().OnlyContain(size => size <= 1000);
            seen.Should().Equal(order == TimeSeriesOrder.OldestFirst ? points : Enumerable.Reverse(points));
        }
    });

    /// <summary>Keyspaces refuses a row's TTL unless the table has TTL switched on.</summary>
    private async Task TtlShouldBeOnAsync(string table, DateTimeOffset at)
    {
        var name = $"{keyspaces.Keyspace}.{table}";
        var key = new object[] { Guid.NewGuid(), "temp", TimeBucketMath.Floor(at, TimeBucket.Day), at };
        await keyspaces.Session.ExecuteAsync(new SimpleStatement(
            $"INSERT INTO {name} (device_id, channel, bucket, ts, reading) VALUES (?, ?, ?, ?, ?) USING TTL 3600",
            [.. key, 3.5]));

        var rows = await keyspaces.Session.ExecuteAsync(new SimpleStatement(
            $"SELECT TTL(reading) FROM {name} WHERE device_id = ? AND channel = ? AND bucket = ? AND ts = ?", key));
        rows.Single().GetValue<int?>(0).Should().BeGreaterThan(0);
    }

    private static TimeSeriesTableMap<TPoint, SensorKey> Table<TPoint>(string table)
        where TPoint : ITimeSeriesPoint<SensorKey>
        => new(new TimeSeriesOptionsBuilder<TPoint, SensorKey>().Table(table).Build());

    /// <summary>Runs a check so that whatever it throws reaches the console masked.</summary>
    private async Task Guarded(Func<Task> check)
    {
        try
        {
            // Connected first: when the sign-in fails, there is no keyspace for the cleanup to drop.
            await keyspaces.ConnectAsync(output);
            await check();
        }
        catch (Exception e)
        {
            throw new InvalidOperationException(
                keyspaces.Mask($"The check failed: {KeyspacesRedaction.Describe(e)}\n{e.StackTrace}"));
        }
    }
}
