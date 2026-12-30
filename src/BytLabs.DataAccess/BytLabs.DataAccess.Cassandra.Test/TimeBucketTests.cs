using System.Globalization;
using BytLabs.DataAccess.Cassandra.TimeSeries;
using FluentAssertions;

namespace BytLabs.DataAccess.Cassandra.Test;

public class TimeBucketTests
{
    private static DateTimeOffset P(string s) => DateTimeOffset.Parse(s, CultureInfo.InvariantCulture);

    [Theory]
    [InlineData("2026-03-15T13:47:12.345Z", TimeBucket.Hour, "2026-03-15T13:00:00Z")]
    [InlineData("2026-03-15T13:47:12.345Z", TimeBucket.Day, "2026-03-15T00:00:00Z")]
    [InlineData("2026-03-15T13:47:12.345Z", TimeBucket.Month, "2026-03-01T00:00:00Z")]
    [InlineData("2026-03-15T23:30:00-05:00", TimeBucket.Day, "2026-03-16T00:00:00Z")] // non-UTC offset floors in UTC
    public void Floor_is_utc(string input, TimeBucket b, string expected)
    {
        var floor = TimeBucketMath.Floor(P(input), b);
        floor.Should().Be(P(expected));
        floor.Offset.Should().Be(TimeSpan.Zero);
    }

    [Fact]
    public void Previous_of_march_month_bucket_is_february()
        => TimeBucketMath.Previous(P("2026-03-01T00:00:00Z"), TimeBucket.Month).Should().Be(P("2026-02-01T00:00:00Z"));

    [Fact]
    public void Next_of_day_bucket_is_next_day()
        => TimeBucketMath.Next(P("2026-03-31T00:00:00Z"), TimeBucket.Day).Should().Be(P("2026-04-01T00:00:00Z"));
}
