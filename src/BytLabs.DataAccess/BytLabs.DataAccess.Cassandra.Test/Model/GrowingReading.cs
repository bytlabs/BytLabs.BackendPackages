using BytLabs.Domain.TimeSeries;

namespace BytLabs.DataAccess.Cassandra.Test.Model;

/// <summary>A point as first deployed: the table is made for this type.</summary>
public sealed record GrowingReading(Guid DeviceId, string Channel, DateTimeOffset Timestamp, double Reading) : ITimeSeriesPoint<SensorKey>
{
    public SensorKey SeriesKey => new(DeviceId, Channel);
}

/// <summary><see cref="GrowingReading"/> after one more property.</summary>
public sealed record GrownReading(Guid DeviceId, string Channel, DateTimeOffset Timestamp, double Reading, int Level = 0) : ITimeSeriesPoint<SensorKey>
{
    public SensorKey SeriesKey => new(DeviceId, Channel);
}

/// <summary><see cref="GrowingReading"/> after two more properties, so that one column is added right after another.</summary>
public sealed record TwiceGrownReading(Guid DeviceId, string Channel, DateTimeOffset Timestamp, double Reading, int Level = 0, string? Note = null)
    : ITimeSeriesPoint<SensorKey>
{
    public SensorKey SeriesKey => new(DeviceId, Channel);
}

/// <summary><see cref="GrowingReading"/> with <c>Reading</c> turned into text, and one more property.</summary>
public sealed record RetypedReading(Guid DeviceId, string Channel, DateTimeOffset Timestamp, string Reading, int Level = 0) : ITimeSeriesPoint<SensorKey>
{
    public SensorKey SeriesKey => new(DeviceId, Channel);
}

/// <summary>A key with one column more than <see cref="SensorKey"/>.</summary>
public sealed record SiteKey(Guid DeviceId, string Channel, string Site);

/// <summary><see cref="GrowingReading"/> keyed by <see cref="SiteKey"/>, and one more property.</summary>
public sealed record SiteReading(Guid DeviceId, string Channel, string Site, DateTimeOffset Timestamp, double Reading, int Level = 0) : ITimeSeriesPoint<SiteKey>
{
    public SiteKey SeriesKey => new(DeviceId, Channel, Site);
}
