using BytLabs.Application.DataAccess.TimeSeries;
using BytLabs.DataAccess.Cassandra.Schema;
using BytLabs.DataAccess.Cassandra.Session;
using BytLabs.DataAccess.Cassandra.Tenancy;
using BytLabs.DataAccess.Cassandra.Test.Model;
using BytLabs.DataAccess.Cassandra.TimeSeries;
using Cassandra;
using FluentAssertions;

namespace BytLabs.DataAccess.Cassandra.Test;

[Collection("cassandra")]
public class TimeSeriesReadTests(CassandraFixture cassandra)
{
    private static readonly DateTimeOffset Day1 = new(2026, 4, 1, 0, 0, 0, TimeSpan.Zero);

    private static async Task<List<SensorReading>> SeedAsync(TimeSeriesHarness h, Guid device, IEnumerable<DateTimeOffset> times)
    {
        var points = times.Select((t, i) => new SensorReading(device, "temp", t, i)).ToList();
        await h.Repository.AppendBatchAsync(points, CancellationToken.None);
        return points;
    }

    private static async Task<List<TimeSeriesPage<SensorReading>>> AllPagesAsync(TimeSeriesHarness h, Guid device, TimeSeriesQuery query, int maxPages = 100)
    {
        var pages = new List<TimeSeriesPage<SensorReading>>();
        string? token = null;
        do
        {
            var page = await h.Repository.QueryRangeAsync(new SensorKey(device, "temp"), query with { ContinuationToken = token }, CancellationToken.None);
            pages.Add(page);
            token = page.ContinuationToken;
        } while (token != null && pages.Count < maxPages);

        pages.Count.Should().BeLessThan(maxPages, "paging must terminate");
        return pages;
    }

    [Fact, Trait("Category", "Cassandra")]
    public async Task Range_newest_first_returns_points_descending_within_bounds()
    {
        using var h = await TimeSeriesHarness.CreateAsync(cassandra, "r_day");
        var device = Guid.NewGuid();
        var points = await SeedAsync(h, device, Enumerable.Range(0, 10).Select(i => Day1.AddHours(6 * i)));

        var items = (await AllPagesAsync(h, device, new TimeSeriesQuery(Day1, Day1.AddDays(2)))).SelectMany(p => p.Items).ToList();

        items.Select(p => p.Timestamp).Should().Equal(points.Where(p => p.Timestamp < Day1.AddDays(2)).Select(p => p.Timestamp).OrderDescending());
        items.Should().HaveCount(8);
        items[0].Should().Be(points[7]);
        items[0].SeriesKey.Should().Be(new SensorKey(device, "temp"));
    }

    [Fact, Trait("Category", "Cassandra")]
    public async Task Byte_array_round_trips()
    {
        var config = cassandra.Config("bytlabs_ts", "Test");
        var options = new TimeSeriesOptionsBuilder<PackedReading, SensorKey>().Table("r_packed").Build();
        var map = new TimeSeriesTableMap<PackedReading, SensorKey>(options);
        using var sessions = new CassandraSessionFactory(config);
        await new CassandraSchemaManager(config, new CassandraKeyspaceResolver(config, null), sessions, [map]).EnsureAllTenantsAsync(CancellationToken.None);
        var repository = new CassandraTimeSeriesRepository<PackedReading, SensorKey>(
            sessions, new PreparedStatementCache(sessions), new CassandraKeyspaceResolver(config, new TestTenants("Test")), map, options, config);

        var device = Guid.NewGuid();
        var points = new[] { 0, 1, 744 }
            .Select((length, i) => new PackedReading(device, "temp", Day1.AddMinutes(i),
                Enumerable.Range(0, length).Select(b => (byte)b).ToArray(), i == 1 ? [7] : null))
            .ToList();
        await repository.AppendBatchAsync(points, CancellationToken.None);

        var items = (await repository.QueryRangeAsync(new SensorKey(device, "temp"),
            new TimeSeriesQuery(Day1, Day1.AddDays(1), Order: TimeSeriesOrder.OldestFirst), CancellationToken.None)).Items;

        items.Should().HaveCount(3);
        for (var i = 0; i < points.Count; i++)
            items[i].Payload.Should().Equal(points[i].Payload);
        items[0].Extra.Should().BeNull();
        items[1].Extra.Should().Equal(7);
        items[2].Extra.Should().BeNull();
    }

    [Fact, Trait("Category", "Cassandra")]
    public async Task Range_end_with_sub_millisecond_ticks_includes_point_just_before_it()
    {
        using var h = await TimeSeriesHarness.CreateAsync(cassandra, "r_day");
        var device = Guid.NewGuid();
        // Stored as Day1+10h exactly; the query ends 0.5 ms later, so the point is inside [From, To).
        var point = Day1.AddHours(10).AddTicks(3_000);
        await SeedAsync(h, device, [point]);

        var items = (await AllPagesAsync(h, device, new TimeSeriesQuery(Day1, Day1.AddHours(10).AddTicks(5_000))))
            .SelectMany(p => p.Items).ToList();

        items.Should().ContainSingle().Which.Timestamp.Should().Be(Day1.AddHours(10));
    }

    [Fact, Trait("Category", "Cassandra")]
    public async Task Range_start_with_sub_millisecond_ticks_excludes_point_just_before_it()
    {
        using var h = await TimeSeriesHarness.CreateAsync(cassandra, "r_day");
        var device = Guid.NewGuid();
        await SeedAsync(h, device, [Day1.AddHours(10)]);

        var items = (await AllPagesAsync(h, device, new TimeSeriesQuery(Day1.AddHours(10).AddTicks(5_000), Day1.AddDays(1))))
            .SelectMany(p => p.Items).ToList();

        items.Should().BeEmpty();
    }

    [Fact, Trait("Category", "Cassandra")]
    public async Task Token_reused_with_the_other_order_is_rejected_as_invalid()
    {
        using var h = await TimeSeriesHarness.CreateAsync(cassandra, "r_day");
        var device = Guid.NewGuid();
        await SeedAsync(h, device, Enumerable.Range(0, 10).Select(i => Day1.AddMinutes(i)));
        var key = new SensorKey(device, "temp");
        var page = await h.Repository.QueryRangeAsync(key, new TimeSeriesQuery(Day1, Day1.AddDays(1), PageSize: 3), CancellationToken.None);

        var reuse = () => h.Repository.QueryRangeAsync(key,
            new TimeSeriesQuery(Day1, Day1.AddDays(1), PageSize: 3, ContinuationToken: page.ContinuationToken, Order: TimeSeriesOrder.OldestFirst),
            CancellationToken.None);

        await reuse.Should().ThrowAsync<ArgumentException>().WithMessage("Invalid continuation token*");
    }

    [Fact, Trait("Category", "Cassandra")]
    public async Task Token_with_corrupted_paging_state_is_rejected_as_invalid()
    {
        using var h = await TimeSeriesHarness.CreateAsync(cassandra, "r_day");
        var device = Guid.NewGuid();
        await SeedAsync(h, device, Enumerable.Range(0, 10).Select(i => Day1.AddMinutes(i)));
        var key = new SensorKey(device, "temp");
        var page = await h.Repository.QueryRangeAsync(key, new TimeSeriesQuery(Day1, Day1.AddDays(1), PageSize: 3), CancellationToken.None);
        var corrupted = ContinuationTokenTestHelper.CorruptPagingState(page.ContinuationToken!);

        var reuse = () => h.Repository.QueryRangeAsync(key,
            new TimeSeriesQuery(Day1, Day1.AddDays(1), PageSize: 3, ContinuationToken: corrupted), CancellationToken.None);

        await reuse.Should().ThrowAsync<ArgumentException>().WithMessage("Invalid continuation token*");
    }

    [Fact, Trait("Category", "Cassandra")]
    public async Task A_good_token_on_a_table_that_is_gone_is_not_called_invalid()
    {
        using var h = await TimeSeriesHarness.CreateAsync(cassandra, "r_dropped");
        var device = Guid.NewGuid();
        await SeedAsync(h, device, Enumerable.Range(0, 10).Select(i => Day1.AddMinutes(i)));
        var key = new SensorKey(device, "temp");
        var page = await h.Repository.QueryRangeAsync(key, new TimeSeriesQuery(Day1, Day1.AddDays(1), PageSize: 3), CancellationToken.None);
        await h.Session.ExecuteAsync(new SimpleStatement($"DROP TABLE {h.KeyspaceOf("Test")}.r_dropped"));

        var next = () => h.Repository.QueryRangeAsync(key,
            new TimeSeriesQuery(Day1, Day1.AddDays(1), PageSize: 3, ContinuationToken: page.ContinuationToken), CancellationToken.None);

        await next.Should().ThrowAsync<InvalidQueryException>();
    }

    [Theory, Trait("Category", "Cassandra")]
    [InlineData(TimeSeriesOrder.NewestFirst)]
    [InlineData(TimeSeriesOrder.OldestFirst)]
    public async Task Range_at_the_edges_of_time_terminates_without_error(TimeSeriesOrder order)
    {
        using var h = await TimeSeriesHarness.CreateAsync(cassandra, "r_day");
        var device = Guid.NewGuid();

        var start = await AllPagesAsync(h, device, new TimeSeriesQuery(DateTimeOffset.MinValue, DateTimeOffset.MinValue.AddDays(2), Order: order));
        var end = await AllPagesAsync(h, device, new TimeSeriesQuery(DateTimeOffset.MaxValue.AddDays(-2), DateTimeOffset.MaxValue, Order: order));

        start.SelectMany(p => p.Items).Should().BeEmpty();
        end.SelectMany(p => p.Items).Should().BeEmpty();
    }

    [Fact, Trait("Category", "Cassandra")]
    public async Task Range_oldest_first_returns_ascending()
    {
        using var h = await TimeSeriesHarness.CreateAsync(cassandra, "r_day");
        var device = Guid.NewGuid();
        var points = await SeedAsync(h, device, Enumerable.Range(0, 10).Select(i => Day1.AddHours(6 * i)));

        var items = (await AllPagesAsync(h, device, new TimeSeriesQuery(Day1.AddHours(6), Day1.AddDays(3), Order: TimeSeriesOrder.OldestFirst)))
            .SelectMany(p => p.Items).ToList();

        items.Should().Equal(points.Skip(1));
    }

    [Fact, Trait("Category", "Cassandra")]
    public async Task Paging_across_bucket_boundary_returns_every_point_once()
    {
        using var h = await TimeSeriesHarness.CreateAsync(cassandra, "r_day");
        var device = Guid.NewGuid();
        var points = await SeedAsync(h, device, Enumerable.Range(0, 25).Select(i => Day1.AddHours(2.5 * i + 0.5)));

        var pages = await AllPagesAsync(h, device, new TimeSeriesQuery(Day1, Day1.AddDays(3), PageSize: 7));
        var items = pages.SelectMany(p => p.Items).ToList();

        pages.Should().OnlyContain(p => p.Items.Count <= 7);
        items.Should().HaveCount(25).And.OnlyHaveUniqueItems();
        items.Should().Equal(points.OrderByDescending(p => p.Timestamp));
    }

    [Fact, Trait("Category", "Cassandra")]
    public async Task Page_size_smaller_than_bucket_uses_driver_paging_state()
    {
        using var h = await TimeSeriesHarness.CreateAsync(cassandra, "r_day");
        var device = Guid.NewGuid();
        var points = await SeedAsync(h, device, Enumerable.Range(0, 20).Select(i => Day1.AddMinutes(i)));

        var pages = await AllPagesAsync(h, device, new TimeSeriesQuery(Day1, Day1.AddDays(1), PageSize: 5));

        pages.Where(p => p.Items.Count > 0).Should().HaveCount(4).And.OnlyContain(p => p.Items.Count == 5);
        pages.SelectMany(p => p.Items).Should().Equal(points.OrderByDescending(p => p.Timestamp));
    }

    [Fact, Trait("Category", "Cassandra")]
    public async Task Sparse_range_returns_empty_page_with_token_after_max_buckets()
    {
        using var h = await TimeSeriesHarness.CreateAsync(cassandra, "r_hour", b => b.Bucket(TimeBucket.Hour).MaxBucketsPerPage(48));
        var device = Guid.NewGuid();
        var to = Day1.AddDays(10);
        var lonely = (await SeedAsync(h, device, [to.AddHours(-100)])).Single();
        var query = new TimeSeriesQuery(to.AddHours(-200), to);

        var first = await h.Repository.QueryRangeAsync(new SensorKey(device, "temp"), query, CancellationToken.None);
        first.Items.Should().BeEmpty();
        first.HasMore.Should().BeTrue();

        var pages = await AllPagesAsync(h, device, query);
        pages.SelectMany(p => p.Items).Should().Equal(lonely);
        pages.Count.Should().BeGreaterThanOrEqualTo(3).And.BeLessThanOrEqualTo(6);
    }

    [Fact, Trait("Category", "Cassandra")]
    public async Task Token_past_range_returns_null_token()
    {
        using var h = await TimeSeriesHarness.CreateAsync(cassandra, "r_day");
        var device = Guid.NewGuid();
        await SeedAsync(h, device, [Day1.AddHours(1)]);

        var page = await h.Repository.QueryRangeAsync(new SensorKey(device, "temp"), new TimeSeriesQuery(Day1, Day1.AddDays(1)), CancellationToken.None);

        page.Items.Should().HaveCount(1);
        page.HasMore.Should().BeFalse();
    }

    [Fact, Trait("Category", "Cassandra")]
    public async Task Malformed_token_throws_argument_exception()
    {
        using var h = await TimeSeriesHarness.CreateAsync(cassandra, "r_day");

        var act = () => h.Repository.QueryRangeAsync(new SensorKey(Guid.NewGuid(), "temp"),
            new TimeSeriesQuery(Day1, Day1.AddDays(1), ContinuationToken: "not-a-token!"), CancellationToken.None);

        await act.Should().ThrowAsync<ArgumentException>().WithMessage("Invalid continuation token*");
    }

    [Fact, Trait("Category", "Cassandra")]
    public async Task Invalid_query_window_throws()
    {
        using var h = await TimeSeriesHarness.CreateAsync(cassandra, "r_day");

        var act = () => h.Repository.QueryRangeAsync(new SensorKey(Guid.NewGuid(), "temp"), new TimeSeriesQuery(Day1, Day1), CancellationToken.None);

        await act.Should().ThrowAsync<ArgumentException>();
    }

    [Fact, Trait("Category", "Cassandra")]
    public async Task Latest_returns_newest_n()
    {
        using var h = await TimeSeriesHarness.CreateAsync(cassandra, "r_day");
        var device = Guid.NewGuid();
        var now = TimeSeriesTableMap<SensorReading, SensorKey>.NormalizeTimestamp(DateTimeOffset.UtcNow);
        var points = await SeedAsync(h, device, Enumerable.Range(0, 10).Select(i => now.AddHours(-5 * i)));

        var latest = await h.Repository.LatestAsync(new SensorKey(device, "temp"), 3, null, CancellationToken.None);

        latest.Should().Equal(points.Take(3));
    }

    [Fact, Trait("Category", "Cassandra")]
    public async Task Latest_stops_at_max_lookback()
    {
        using var h = await TimeSeriesHarness.CreateAsync(cassandra, "r_day", b => b.MaxLookback(TimeSpan.FromDays(30)));
        var device = Guid.NewGuid();
        await SeedAsync(h, device, [DateTimeOffset.UtcNow.AddDays(-40)]);

        (await h.Repository.LatestAsync(new SensorKey(device, "temp"), 5, null, CancellationToken.None)).Should().BeEmpty();
    }

    [Fact, Trait("Category", "Cassandra")]
    public async Task Latest_respects_since()
    {
        using var h = await TimeSeriesHarness.CreateAsync(cassandra, "r_day");
        var device = Guid.NewGuid();
        var now = TimeSeriesTableMap<SensorReading, SensorKey>.NormalizeTimestamp(DateTimeOffset.UtcNow);
        var points = await SeedAsync(h, device, [now.AddMinutes(-1), now.AddHours(-3), now.AddDays(-2)]);

        var latest = await h.Repository.LatestAsync(new SensorKey(device, "temp"), 10, now.AddHours(-4), CancellationToken.None);

        latest.Should().Equal(points.Take(2));
    }

    [Theory, Trait("Category", "Cassandra")]
    [InlineData(0)]
    [InlineData(5001)]
    public async Task Latest_count_out_of_range_throws(int count)
    {
        using var h = await TimeSeriesHarness.CreateAsync(cassandra, "r_day");

        var act = () => h.Repository.LatestAsync(new SensorKey(Guid.NewGuid(), "temp"), count, null, CancellationToken.None);

        await act.Should().ThrowAsync<ArgumentOutOfRangeException>();
    }
}
