namespace BytLabs.Application.DataAccess.TimeSeries;

/// <summary>
/// The order in which a time-range read returns points.
/// </summary>
public enum TimeSeriesOrder
{
    /// <summary>Newest point first (the default).</summary>
    NewestFirst,

    /// <summary>Oldest point first.</summary>
    OldestFirst
}

/// <summary>
/// A bounded time-range read over one series.
/// </summary>
/// <param name="From">Inclusive start of the window.</param>
/// <param name="To">Exclusive end of the window: the range is <c>[From, To)</c>.</param>
/// <param name="PageSize">Maximum number of points per page, 1 to 5000.</param>
/// <param name="ContinuationToken">
/// Opaque token returned by the previous page of the <b>same</b> query; <c>null</c> for the first page.
/// </param>
/// <param name="Order">The order points are returned in.</param>
public sealed record TimeSeriesQuery(
    DateTimeOffset From,
    DateTimeOffset To,
    int PageSize = 500,
    string? ContinuationToken = null,
    TimeSeriesOrder Order = TimeSeriesOrder.NewestFirst)
{
    /// <summary>The largest page size a query may ask for.</summary>
    public const int MaxPageSize = 5000;

    /// <summary>
    /// Checks that the window is non-empty and the page size is within range.
    /// </summary>
    /// <exception cref="ArgumentException"><see cref="From"/> is not before <see cref="To"/>.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><see cref="PageSize"/> is outside 1..5000.</exception>
    public void Validate()
    {
        if (From >= To)
            throw new ArgumentException($"The time window is empty: From ({From:O}) must be before To ({To:O}).", nameof(From));

        if (PageSize < 1 || PageSize > MaxPageSize)
            throw new ArgumentOutOfRangeException(nameof(PageSize), PageSize, $"PageSize must be between 1 and {MaxPageSize}.");
    }
}

/// <summary>
/// One page of a time-range read.
/// </summary>
/// <typeparam name="TPoint">The point type.</typeparam>
/// <param name="Items">The points on this page; may be empty even when more pages follow.</param>
/// <param name="ContinuationToken">Opaque token for the next page, or <c>null</c> when the range is exhausted.</param>
public sealed record TimeSeriesPage<TPoint>(IReadOnlyList<TPoint> Items, string? ContinuationToken)
{
    /// <summary>
    /// Gets whether another page may follow (the continuation token is set).
    /// </summary>
    public bool HasMore => ContinuationToken != null;
}
