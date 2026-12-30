using BytLabs.Application.DataAccess.TimeSeries;
using BytLabs.DataAccess.Cassandra.Configuration;
using BytLabs.DataAccess.Cassandra.Test.Model;
using BytLabs.DataAccess.Cassandra.TimeSeries;
using BytLabs.Infrastructure.Exceptions;
using Cassandra;
using FluentAssertions;
using Repository = BytLabs.DataAccess.Cassandra.TimeSeries.CassandraTimeSeriesRepository<
    BytLabs.DataAccess.Cassandra.Test.Model.SensorReading, BytLabs.DataAccess.Cassandra.Test.Model.SensorKey>;

namespace BytLabs.DataAccess.Cassandra.Test;

[Collection("cassandra")]
public class TimeSeriesDeleteTests(CassandraFixture cassandra)
{
    private static readonly DateTimeOffset Day1 = new(2026, 4, 1, 0, 0, 0, TimeSpan.Zero);

    private Task<TimeSeriesHarness> HarnessAsync(string table, bool discriminator = false)
    {
        var config = cassandra.Config("bytlabs_del", "Test", "Other");
        config.MaxRowsPerDelete = 10;
        return TimeSeriesHarness.CreateAsync(config, table, discriminator ? b => b.Discriminator(p => p.Sequence) : null);
    }

    private static async Task SeedAsync(TimeSeriesHarness h, SensorKey key, IEnumerable<DateTimeOffset> times)
        => await h.Repository.AppendBatchAsync(
            times.Select((t, i) => new SensorReading(key.DeviceId, key.Channel, t, i, i)).ToList(), CancellationToken.None);

    private static async Task<List<DateTimeOffset>> TimesAsync(TimeSeriesHarness h, SensorKey key)
    {
        var page = await h.Repository.QueryRangeAsync(key,
            new TimeSeriesQuery(Day1.AddDays(-10), Day1.AddDays(10), PageSize: 5000, Order: TimeSeriesOrder.OldestFirst), CancellationToken.None);
        page.HasMore.Should().BeFalse();
        return page.Items.Select(p => p.Timestamp).ToList();
    }

    private static Task DeleteAsync(TimeSeriesHarness h, SensorKey key, DateTimeOffset from, DateTimeOffset to)
        => h.Repository.DeleteRangeAsync(key, from, to, CancellationToken.None);

    private static SensorKey NewKey() => new(Guid.NewGuid(), "temp");

    [Fact, Trait("Category", "Cassandra")]
    public async Task Deletes_only_the_window()
    {
        using var h = await HarnessAsync("d_window");
        var key = NewKey();
        var times = Enumerable.Range(0, 72).Select(i => Day1.AddHours(i)).ToList();
        await SeedAsync(h, key, times);
        var from = Day1.AddHours(12);
        var to = Day1.AddDays(2).AddHours(12);

        await DeleteAsync(h, key, from, to);

        (await TimesAsync(h, key)).Should().Equal(times.Where(t => t < from || t >= to));
    }

    [Fact, Trait("Category", "Cassandra")]
    public async Task Deletes_more_rows_than_one_piece()
    {
        using var h = await HarnessAsync("d_pieces");
        var key = NewKey();
        var inside = Enumerable.Range(0, 35).Select(i => Day1.AddHours(1).AddSeconds(i)).ToList();
        DateTimeOffset[] outside = [Day1.AddMinutes(30), Day1.AddHours(2), Day1.AddHours(3)];
        await SeedAsync(h, key, inside.Concat(outside));

        await DeleteAsync(h, key, Day1.AddHours(1), Day1.AddHours(2));

        (await TimesAsync(h, key)).Should().Equal(outside);
    }

    [Fact, Trait("Category", "Cassandra")]
    public async Task Bounds_are_rounded_as_the_reads_round_them()
    {
        using var h = await HarnessAsync("d_round");
        var key = NewKey();
        var times = Enumerable.Range(0, 4).Select(i => Day1.AddMilliseconds(i)).ToList();
        await SeedAsync(h, key, times);

        // Rounded up: [1 ms, 3 ms).
        await DeleteAsync(h, key, Day1.AddTicks(1), Day1.AddMilliseconds(2).AddTicks(1));

        (await TimesAsync(h, key)).Should().Equal(times[0], times[3]);
    }

    [Fact, Trait("Category", "Cassandra")]
    public async Task Leaves_other_series_and_other_tenants()
    {
        using var h = await HarnessAsync("d_others");
        var key = NewKey();
        var channel = key with { Channel = "pressure" };
        var device = NewKey();
        var times = Enumerable.Range(0, 15).Select(i => Day1.AddMinutes(i)).ToList();
        foreach (var series in new[] { key, channel, device })
            await SeedAsync(h, series, times);
        h.Tenants.Current = "Other";
        await SeedAsync(h, key, times);
        h.Tenants.Current = "Test";

        await DeleteAsync(h, key, Day1, Day1.AddDays(1));

        (await TimesAsync(h, key)).Should().BeEmpty();
        (await TimesAsync(h, channel)).Should().Equal(times);
        (await TimesAsync(h, device)).Should().Equal(times);
        h.Tenants.Current = "Other";
        (await TimesAsync(h, key)).Should().Equal(times);
    }

    [Theory, Trait("Category", "Cassandra")]
    // Lying across the edge of a piece of 10, and more of them than a whole piece.
    [InlineData(8, 5)]
    [InlineData(3, 25)]
    public async Task Rows_sharing_a_millisecond_all_go(int before, int sharing)
    {
        using var h = await HarnessAsync("d_shared", discriminator: true);
        var key = NewKey();
        var shared = Day1.AddMinutes(1);
        var times = Enumerable.Range(0, before).Select(i => Day1.AddSeconds(i))
            .Concat(Enumerable.Repeat(shared, sharing))
            .Append(shared.AddMilliseconds(1))
            .Append(Day1.AddMinutes(2))
            .ToList();
        await SeedAsync(h, key, times);

        await DeleteAsync(h, key, Day1, Day1.AddMinutes(2));

        (await TimesAsync(h, key)).Should().Equal(Day1.AddMinutes(2));
    }

    [Fact, Trait("Category", "Cassandra")]
    public async Task Empty_range_does_nothing()
    {
        using var h = await HarnessAsync("d_empty");
        var key = NewKey();
        await SeedAsync(h, key, [Day1, Day1.AddHours(2)]);

        await DeleteAsync(h, key, Day1.AddHours(1), Day1.AddHours(2));
        // No stored time lies in it.
        await DeleteAsync(h, key, Day1.AddTicks(1), Day1.AddTicks(2));

        (await TimesAsync(h, key)).Should().Equal(Day1, Day1.AddHours(2));
    }

    [Theory, Trait("Category", "Cassandra")]
    [InlineData(0)]
    [InlineData(-1)]
    public async Task From_not_before_to_throws(int width)
    {
        using var h = await HarnessAsync("d_bad");

        var act = () => DeleteAsync(h, NewKey(), Day1, Day1.AddHours(width));

        await act.Should().ThrowAsync<ArgumentException>();
    }

    [Fact, Trait("Category", "Cassandra")]
    public async Task A_cancelled_call_deletes_nothing()
    {
        using var h = await HarnessAsync("d_cancel");
        var key = NewKey();
        await SeedAsync(h, key, [Day1]);

        var act = () => h.Repository.DeleteRangeAsync(key, Day1, Day1.AddDays(1), new CancellationToken(canceled: true));

        await act.Should().ThrowAsync<OperationCanceledException>();
        (await TimesAsync(h, key)).Should().Equal(Day1);
    }

    [Fact]
    public async Task A_refused_piece_is_cut_until_the_server_takes_it()
    {
        // 16 ms with one row each; the server takes 3 rows at most.
        var rows = Enumerable.Range(0, 16).Select(i => Day1.AddMilliseconds(i)).ToList();
        var taken = new List<(DateTimeOffset From, DateTimeOffset To)>();

        await Repository.DeletePieceAsync(Day1, Day1.AddMilliseconds(16), (from, to) =>
        {
            if (rows.Count(t => t >= from && t < to) > 3)
                return Task.FromException(Refusal());
            taken.Add((from, to));
            return Task.CompletedTask;
        });

        taken.Should().HaveCount(8);
        taken[0].From.Should().Be(Day1);
        taken[^1].To.Should().Be(Day1.AddMilliseconds(16));
        taken.Skip(1).Select(p => p.From).Should().Equal(taken.SkipLast(1).Select(p => p.To), "the parts join up, oldest first");
    }

    [Fact]
    public async Task A_piece_of_one_millisecond_that_is_refused_surfaces()
    {
        var sent = 0;

        var act = () => Repository.DeletePieceAsync(Day1, Day1.AddMilliseconds(4), (_, _) =>
        {
            sent++;
            return Task.FromException(Refusal());
        });

        await act.Should().ThrowAsync<InvalidQueryException>().WithMessage("Range delete requests are limited*");
        sent.Should().Be(3, "4 ms, 2 ms, 1 ms");
    }

    [Fact]
    public async Task Another_refusal_of_a_piece_surfaces_at_once()
    {
        var sent = 0;

        var act = () => Repository.DeletePieceAsync(Day1, Day1.AddDays(1), (_, _) =>
        {
            sent++;
            return Task.FromException(new InvalidQueryException("unconfigured table"));
        });

        await act.Should().ThrowAsync<InvalidQueryException>().WithMessage("unconfigured table");
        sent.Should().Be(1);
    }

    // Keyspaces deletes a range in the background: the rows can still be read for a while.
    [Fact]
    public async Task The_walk_goes_on_while_deleted_rows_can_still_be_read()
    {
        var rows = Enumerable.Range(0, 7).Select(i => Day1.AddMilliseconds(i))
            .Concat(Enumerable.Repeat(Day1.AddMilliseconds(7), 6))
            .Append(Day1.AddMilliseconds(8))
            .ToList();
        var end = Day1.AddMilliseconds(9);
        var deletes = new List<(DateTimeOffset From, DateTimeOffset To)>();
        var reads = 0;

        await Repository.DeleteBucketAsync(Day1, end, maxRows: 5,
            (from, to) =>
            {
                (++reads).Should().BeLessThan(20, "the walk must end");
                return Task.FromResult<IReadOnlyList<DateTimeOffset>>(rows.Where(t => t >= from && t < to).Take(5).ToList());
            },
            (from, to) =>
            {
                deletes.Add((from, to));
                return Task.CompletedTask;
            },
            at =>
            {
                deletes.Add((at, at.AddMilliseconds(1)));
                return Task.CompletedTask;
            });

        deletes.Should().OnlyContain(d => d.From >= Day1 && d.To <= end);
        rows.Should().OnlyContain(t => deletes.Any(d => t >= d.From && t < d.To));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void A_piece_of_less_than_one_row_is_refused(int rows)
    {
        var config = new CassandraDatabaseConfiguration { ContactPoints = ["x"], MaxRowsPerDelete = rows };

        var act = () => new Session.CassandraSessionFactory(config);

        act.Should().Throw<InfrastructureException>().WithMessage("*MaxRowsPerDelete*");
    }

    private static InvalidQueryException Refusal()
        => new("Range delete requests are limited in the amount of items that can be deleted in a single range.");
}
