using BytLabs.DataAccess.Cassandra.Test.Model;
using BytLabs.DataAccess.Cassandra.TimeSeries;
using BytLabs.Infrastructure.Exceptions;
using FluentAssertions;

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
}
