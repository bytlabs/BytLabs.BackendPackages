using BytLabs.Application.DataAccess.TimeSeries;
using FluentAssertions;
using Xunit;

namespace BytLabs.Application.Test;

public class TimeSeriesQueryTests
{
    private static readonly DateTimeOffset T0 = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Validate_throws_when_From_is_not_before_To()
        => FluentActions.Invoking(() => new TimeSeriesQuery(T0, T0).Validate()).Should().Throw<ArgumentException>();

    [Theory, InlineData(0), InlineData(-1), InlineData(5001)]
    public void Validate_throws_for_page_size_outside_1_to_5000(int size)
        => FluentActions.Invoking(() => new TimeSeriesQuery(T0, T0.AddHours(1), size).Validate()).Should().Throw<ArgumentOutOfRangeException>();

    [Fact]
    public void Validate_accepts_a_bounded_window() => new TimeSeriesQuery(T0, T0.AddDays(1)).Validate();

    [Fact]
    public void Page_HasMore_follows_token()
    {
        new TimeSeriesPage<int>([], "x").HasMore.Should().BeTrue();
        new TimeSeriesPage<int>([1], null).HasMore.Should().BeFalse();
    }
}
