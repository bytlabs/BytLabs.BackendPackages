namespace BytLabs.Domain.TimeSeries;

/// <summary>
/// A single reading in a time series: a value set identified by the series it belongs to and the
/// instant it was taken.
/// </summary>
/// <typeparam name="TSeriesKey">The type identifying the series (e.g. a vehicle or a device + channel).</typeparam>
/// <remarks>
/// Time-series points are not aggregates: they carry no identity of their own beyond
/// <c>(SeriesKey, Timestamp)</c> and raise no domain events. Storing the same point twice is an
/// idempotent upsert.
/// </remarks>
public interface ITimeSeriesPoint<out TSeriesKey>
{
    /// <summary>
    /// Gets the key of the series this point belongs to.
    /// </summary>
    TSeriesKey SeriesKey { get; }

    /// <summary>
    /// Gets the instant the point was taken. Stores normalise it to UTC; the Cassandra store keeps
    /// millisecond precision.
    /// </summary>
    DateTimeOffset Timestamp { get; }
}
