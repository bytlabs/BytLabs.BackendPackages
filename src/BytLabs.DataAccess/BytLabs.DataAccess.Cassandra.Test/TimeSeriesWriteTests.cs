using BytLabs.DataAccess.Cassandra.Schema;
using BytLabs.DataAccess.Cassandra.Session;
using BytLabs.DataAccess.Cassandra.Tenancy;
using BytLabs.DataAccess.Cassandra.Test.Model;
using BytLabs.DataAccess.Cassandra.TimeSeries;
using BytLabs.Infrastructure.Exceptions;
using FluentAssertions;
using Microsoft.Extensions.Time.Testing;
using Moq;

namespace BytLabs.DataAccess.Cassandra.Test;

[Collection("cassandra")]
public class TimeSeriesWriteTests(CassandraFixture cassandra)
{
    private static readonly DateTimeOffset T0 = new(2026, 3, 15, 10, 30, 0, 125, TimeSpan.Zero);

    [Fact, Trait("Category", "Cassandra")]
    public async Task Append_writes_row_in_floor_bucket()
    {
        using var h = await TimeSeriesHarness.CreateAsync(cassandra, "w_plain");
        var device = Guid.NewGuid();

        await h.Repository.AppendAsync(new SensorReading(device, "temp", T0, 21.5), CancellationToken.None);

        var row = (await h.RowsAsync("Test", device)).Single();
        row.GetValue<DateTimeOffset>("bucket").Should().Be(TimeBucketMath.Floor(T0, TimeBucket.Day));
        row.GetValue<DateTimeOffset>("ts").Should().Be(T0);
        row.GetValue<double>("reading").Should().Be(21.5);
        row.GetValue<string>("quality").Should().Be("Good");
    }

    [Fact, Trait("Category", "Cassandra")]
    public async Task Append_same_point_twice_keeps_one_row()
    {
        using var h = await TimeSeriesHarness.CreateAsync(cassandra, "w_plain");
        var device = Guid.NewGuid();
        var point = new SensorReading(device, "temp", T0, 1);

        await h.Repository.AppendAsync(point, CancellationToken.None);
        await h.Repository.AppendAsync(point, CancellationToken.None);

        (await h.RowsAsync("Test", device)).Should().HaveCount(1);
    }

    [Fact, Trait("Category", "Cassandra")]
    public async Task Append_sub_millisecond_variants_collapse_to_one_row()
    {
        using var h = await TimeSeriesHarness.CreateAsync(cassandra, "w_plain");
        var device = Guid.NewGuid();

        await h.Repository.AppendAsync(new SensorReading(device, "temp", T0, 1), CancellationToken.None);
        await h.Repository.AppendAsync(new SensorReading(device, "temp", T0.AddTicks(4000).ToOffset(TimeSpan.FromHours(5)), 2), CancellationToken.None);

        var row = (await h.RowsAsync("Test", device)).Single();
        row.GetValue<DateTimeOffset>("ts").Should().Be(T0);
        row.GetValue<double>("reading").Should().Be(2, "same series and millisecond is last-write-wins");
    }

    [Theory, Trait("Category", "Cassandra")]
    [InlineData(false, 0)]
    [InlineData(true, 0)]
    // So many in between that the two would not be in one batch statement.
    [InlineData(false, 40)]
    [InlineData(true, 40)]
    public async Task The_last_of_two_points_at_one_moment_in_a_batch_is_stored_whole(bool otherWayRound, int inBetween)
    {
        using var h = await TimeSeriesHarness.CreateAsync(cassandra, "w_plain");
        var device = Guid.NewGuid();
        // Each has the higher value in some columns, which is what Cassandra keeps for two writes at one time.
        SensorReading[] points =
        [
            new(device, "temp", T0, 9, Sequence: 1, SensorQuality.Suspect, Counter: 5),
            new(device, "temp", T0.AddTicks(4000).ToOffset(TimeSpan.FromHours(5)), 2, Sequence: 7, SensorQuality.Good, Counter: null),
        ];
        if (otherWayRound)
            Array.Reverse(points);
        var between = Enumerable.Range(1, inBetween).Select(i => new SensorReading(device, "temp", T0.AddSeconds(i), i));

        await h.Repository.AppendBatchAsync([points[0], .. between, points[1]], CancellationToken.None);

        var rows = await h.RowsAsync("Test", device);
        rows.Should().HaveCount(inBetween + 1);
        h.Map.Materialize(rows.Single(r => r.GetValue<DateTimeOffset>("ts") == T0))
            .Should().Be(points[1] with { Timestamp = T0 });
    }

    [Fact, Trait("Category", "Cassandra")]
    public async Task Points_at_one_moment_in_a_batch_are_kept_per_discriminator()
    {
        using var h = await TimeSeriesHarness.CreateAsync(cassandra, "w_disc", b => b.Discriminator(p => p.Sequence));
        var device = Guid.NewGuid();

        await h.Repository.AppendBatchAsync(
            [
                new SensorReading(device, "temp", T0, 9, Sequence: 1), new SensorReading(device, "temp", T0, 3, Sequence: 2),
                new SensorReading(device, "temp", T0, 1, Sequence: 1)
            ], CancellationToken.None);

        (await h.RowsAsync("Test", device)).Select(r => (r.GetValue<int>("sequence"), r.GetValue<double>("reading")))
            .Should().BeEquivalentTo(new[] { (1, 1d), (2, 3d) });
    }

    [Fact, Trait("Category", "Cassandra")]
    public async Task An_expired_point_does_not_replace_a_live_one_at_the_same_moment()
    {
        using var h = await TimeSeriesHarness.CreateAsync(cassandra, "w_expiry");
        var device = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;

        await Clocked(h, now).AppendBatchAsync(
            [new SensorReading(device, "temp", T0, 60), new SensorReading(device, "temp", T0, -60)],
            p => now.AddMinutes(p.Reading), CancellationToken.None);

        (await h.RowsAsync("Test", device)).Single().GetValue<double>("reading").Should().Be(60);
    }

    [Fact, Trait("Category", "Cassandra")]
    public async Task The_ttl_is_counted_from_after_the_wait_for_the_schema()
    {
        using var h = await TimeSeriesHarness.CreateAsync(cassandra, "w_expiry");
        var device = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;
        SensorReading At(int minute, double hours) => new(device, "temp", T0.AddMinutes(minute), hours);

        // Making the schema takes an hour, so what had half an hour left is not written.
        await SlowSchema(h, now, TimeSpan.FromHours(1)).AppendBatchAsync([At(0, 0.5), At(1, 3)], p => now.AddHours(p.Reading), CancellationToken.None);
        await SlowSchema(h, now, TimeSpan.FromHours(1)).AppendAsync(At(2, 0.5), now.AddHours(0.5), CancellationToken.None);
        await SlowSchema(h, now, TimeSpan.FromHours(1)).AppendAsync(At(3, 3), now.AddHours(3), CancellationToken.None);

        (await TtlsAsync(h, device)).Should().HaveCount(2).And.OnlyContain(ttl => ttl > 7140 && ttl <= 7200);
    }

    [Fact, Trait("Category", "Cassandra")]
    public async Task Same_millisecond_different_sequence_kept_when_discriminator_set()
    {
        using var h = await TimeSeriesHarness.CreateAsync(cassandra, "w_disc", b => b.Discriminator(p => p.Sequence));
        var device = Guid.NewGuid();

        await h.Repository.AppendAsync(new SensorReading(device, "temp", T0, 1, Sequence: 1), CancellationToken.None);
        await h.Repository.AppendAsync(new SensorReading(device, "temp", T0, 2, Sequence: 2), CancellationToken.None);
        await h.Repository.AppendAsync(new SensorReading(device, "temp", T0, 2, Sequence: 2), CancellationToken.None);

        (await h.RowsAsync("Test", device)).Should().HaveCount(2);
    }

    [Fact, Trait("Category", "Cassandra")]
    public async Task Null_overwrites_by_default()
    {
        using var h = await TimeSeriesHarness.CreateAsync(cassandra, "w_plain");
        var device = Guid.NewGuid();

        await h.Repository.AppendAsync(new SensorReading(device, "temp", T0, 1, Counter: 5), CancellationToken.None);
        await h.Repository.AppendAsync(new SensorReading(device, "temp", T0, 1, Counter: null), CancellationToken.None);

        (await h.RowsAsync("Test", device)).Single().GetValue<long?>("counter").Should().BeNull();
    }

    [Fact, Trait("Category", "Cassandra")]
    public async Task Null_is_left_unset_when_asked()
    {
        using var h = await TimeSeriesHarness.CreateAsync(cassandra, "w_unset", b => b.LeaveNullsUnset());
        var device = Guid.NewGuid();

        await h.Repository.AppendAsync(new SensorReading(device, "temp", T0, 1, Counter: 5), CancellationToken.None);
        await h.Repository.AppendAsync(new SensorReading(device, "temp", T0, 1, Counter: null), CancellationToken.None);

        (await h.RowsAsync("Test", device)).Single().GetValue<long?>("counter").Should().Be(5);
    }

    [Fact, Trait("Category", "Cassandra")]
    public async Task Ttl_is_written()
    {
        using var h = await TimeSeriesHarness.CreateAsync(cassandra, "w_ttl", b => b.Ttl(TimeSpan.FromHours(1)));
        var device = Guid.NewGuid();

        await h.Repository.AppendBatchAsync([new SensorReading(device, "temp", T0, 1), new SensorReading(device, "temp", T0.AddDays(1), 1)], CancellationToken.None);
        await h.Repository.AppendAsync(new SensorReading(device, "temp", T0.AddMinutes(1), 1), CancellationToken.None);

        var ttls = (await h.RowsAsync("Test", device, "TTL(reading) AS t")).Select(r => r.GetValue<int>("t")).ToList();
        ttls.Should().HaveCount(3).And.OnlyContain(t => t > 3500 && t <= 3600);
    }

    [Fact, Trait("Category", "Cassandra")]
    public async Task Batch_spanning_three_buckets_and_65_points_writes_all()
    {
        using var h = await TimeSeriesHarness.CreateAsync(cassandra, "w_plain");
        var device = Guid.NewGuid();
        var day = TimeBucketMath.Floor(T0, TimeBucket.Day);
        var points = Enumerable.Range(0, 65)
            .Select(i => new SensorReading(device, "temp", day.AddDays(i % 3).AddMinutes(i), i))
            .ToList();
        points.Add(new SensorReading(device, "humidity", day, 50)); // a second series in the same call

        await h.Repository.AppendBatchAsync(points, CancellationToken.None);

        var rows = await h.RowsAsync("Test", device);
        rows.Should().HaveCount(66);
        rows.Select(r => r.GetValue<DateTimeOffset>("bucket")).Distinct().Should().HaveCount(3);
    }

    [Fact, Trait("Category", "Cassandra")]
    public async Task Empty_batch_is_a_no_op()
    {
        using var h = await TimeSeriesHarness.CreateAsync(cassandra, "w_plain");
        await h.Repository.AppendBatchAsync([], CancellationToken.None);
    }

    [Fact, Trait("Category", "Cassandra")]
    public async Task Tenant_A_write_is_invisible_in_tenant_B_keyspace()
    {
        using var h = await TimeSeriesHarness.CreateAsync(cassandra, "w_plain", null, "TenantA", "TenantB");
        var device = Guid.NewGuid();

        h.Tenants.Current = "TenantA";
        await h.Repository.AppendAsync(new SensorReading(device, "temp", T0, 1), CancellationToken.None);

        (await h.RowsAsync("TenantA", device)).Should().HaveCount(1);
        (await h.RowsAsync("TenantB", device)).Should().BeEmpty();
        h.KeyspaceOf("TenantA").Should().NotBe(h.KeyspaceOf("TenantB"));
    }

    [Fact, Trait("Category", "Cassandra")]
    public async Task Unknown_tenant_append_throws_infrastructure_exception()
    {
        using var h = await TimeSeriesHarness.CreateAsync(cassandra, "w_plain");
        h.Tenants.Current = "Intruder";

        var act = () => h.Repository.AppendAsync(new SensorReading(Guid.NewGuid(), "temp", T0, 1), CancellationToken.None);

        await act.Should().ThrowAsync<InfrastructureException>().WithMessage("*'Intruder'*");
    }

    [Fact, Trait("Category", "Cassandra")]
    public async Task Each_row_gets_its_own_ttl()
    {
        using var h = await TimeSeriesHarness.CreateAsync(cassandra, "w_expiry");
        var device = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;

        await Clocked(h, now).AppendBatchAsync(
            [new SensorReading(device, "temp", T0, 1), new SensorReading(device, "temp", T0.AddMinutes(1), 2)],
            p => now.AddHours(p.Reading), CancellationToken.None);

        var ttls = await TtlsAsync(h, device);
        ttls[0].Should().BeInRange(3540, 3600);
        ttls[1].Should().BeInRange(7140, 7200);
    }

    [Fact]
    public void Ttl_is_rounded_up_to_a_second()
    {
        CassandraTimeSeriesRepository<SensorReading, SensorKey>.TtlSeconds(T0.AddSeconds(1.2), null, T0, out var expired)
            .Should().Be(2);
        expired.Should().BeFalse();
    }

    [Fact, Trait("Category", "Cassandra")]
    public async Task A_row_past_its_expiry_is_not_written()
    {
        using var h = await TimeSeriesHarness.CreateAsync(cassandra, "w_expiry");
        var device = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;
        var repository = Clocked(h, now);

        await repository.AppendBatchAsync(
            [new SensorReading(device, "temp", T0, -1), new SensorReading(device, "temp", T0.AddMinutes(1), 0), new SensorReading(device, "temp", T0.AddMinutes(2), 3600)],
            p => now.AddSeconds(p.Reading), CancellationToken.None);
        await repository.AppendAsync(new SensorReading(device, "temp", T0.AddMinutes(3), 4), now, CancellationToken.None);

        (await h.RowsAsync("Test", device)).Select(r => r.GetValue<double>("reading")).Should().Equal(3600);
    }

    [Fact, Trait("Category", "Cassandra")]
    public async Task A_batch_with_every_row_expired_does_nothing()
    {
        using var h = await TimeSeriesHarness.CreateAsync(cassandra, "w_expiry");
        h.Tenants.Current = "Nobody"; // no keyspace: reaching for one would throw
        var now = DateTimeOffset.UtcNow;
        var repository = Clocked(h, now);
        var point = new SensorReading(Guid.NewGuid(), "temp", T0, 1);

        await repository.AppendBatchAsync([point], _ => now, CancellationToken.None);
        await repository.AppendAsync(point, now.AddSeconds(-1), CancellationToken.None);
    }

    [Fact, Trait("Category", "Cassandra")]
    public async Task Null_expiry_uses_the_table_ttl()
    {
        using var kept = await TimeSeriesHarness.CreateAsync(cassandra, "w_ttl", b => b.Ttl(TimeSpan.FromHours(1)));
        using var plain = await TimeSeriesHarness.CreateAsync(cassandra, "w_expiry");
        var device = Guid.NewGuid();
        var point = new SensorReading(device, "temp", T0, 1);

        await kept.Repository.AppendAsync(point, null, CancellationToken.None);
        await plain.Repository.AppendBatchAsync([point], _ => null, CancellationToken.None);

        (await TtlsAsync(kept, device)).Single().Should().BeInRange(3540, 3600);
        (await TtlsAsync(plain, device)).Single().Should().BeNull();
    }

    [Theory, Trait("Category", "Cassandra")]
    [InlineData("w_ttl", 1)]
    [InlineData("w_expiry", null)]
    public async Task A_rows_own_expiry_beats_the_table_ttl_in_one_batch(string table, int? tableHours)
    {
        using var h = await TimeSeriesHarness.CreateAsync(cassandra, table, tableHours is { } hours ? b => b.Ttl(TimeSpan.FromHours(hours)) : null);
        var device = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;

        // Same series and day: one partition, one batch.
        await Clocked(h, now).AppendBatchAsync(
            [new SensorReading(device, "temp", T0, 0), new SensorReading(device, "temp", T0.AddMinutes(1), 2)],
            p => p.Reading == 0 ? null : now.AddHours(p.Reading), CancellationToken.None);

        var ttls = await TtlsAsync(h, device);
        if (tableHours == null)
            ttls[0].Should().BeNull();
        else
            ttls[0].Should().BeInRange(3540, 3600);
        ttls[1].Should().BeInRange(7140, 7200);
    }

    [Fact]
    public void An_expiry_over_20_years_is_capped()
        => CassandraTimeSeriesRepository<SensorReading, SensorKey>.TtlSeconds(T0.AddYears(25), null, T0, out _)
            .Should().Be(630_720_000);

    private static CassandraTimeSeriesRepository<SensorReading, SensorKey> Clocked(TimeSeriesHarness h, DateTimeOffset now)
        => new(h.Sessions, new PreparedStatementCache(h.Sessions), new CassandraKeyspaceResolver(h.Config, h.Tenants),
            h.Map, h.Map.Options, h.Config, new FakeTimeProvider(now));

    /// <summary>A repository that waits <paramref name="takes"/> for its schema, on a clock of its own.</summary>
    private static CassandraTimeSeriesRepository<SensorReading, SensorKey> SlowSchema(TimeSeriesHarness h, DateTimeOffset now, TimeSpan takes)
    {
        var clock = new FakeTimeProvider(now);
        var schema = new Mock<ICassandraSchemaManager>();
        schema.Setup(s => s.EnsureTenantSchemaAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns(() =>
            {
                clock.Advance(takes);
                return Task.CompletedTask;
            });
        return new(h.Sessions, new PreparedStatementCache(h.Sessions), new CassandraKeyspaceResolver(h.Config, h.Tenants),
            h.Map, h.Map.Options, h.Config, clock, new TenantSchemaGate(schema.Object));
    }

    /// <summary><c>TTL(reading)</c> of one device's rows, oldest first.</summary>
    private static async Task<List<int?>> TtlsAsync(TimeSeriesHarness h, Guid device)
        => (await h.RowsAsync("Test", device, "ts, TTL(reading) AS t")).OrderBy(r => r.GetValue<DateTimeOffset>("ts")).Select(r => r.GetValue<int?>("t")).ToList();
}
