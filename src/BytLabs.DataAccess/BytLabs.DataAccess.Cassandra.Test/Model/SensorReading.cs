using BytLabs.Domain.TimeSeries;

namespace BytLabs.DataAccess.Cassandra.Test.Model;

/// <summary>Identifies one sensor channel of a device.</summary>
public sealed record SensorKey(Guid DeviceId, string Channel);

public enum SensorQuality
{
    Good,
    Suspect
}

/// <summary>A reading. <c>DeviceId</c>/<c>Channel</c> repeat the key columns; <c>Sequence</c> can be used as discriminator.</summary>
public sealed record SensorReading(
    Guid DeviceId,
    string Channel,
    DateTimeOffset Timestamp,
    double Reading,
    int Sequence = 0,
    SensorQuality Quality = SensorQuality.Good,
    long? Counter = null) : ITimeSeriesPoint<SensorKey>
{
    public SensorKey SeriesKey => new(DeviceId, Channel);
}

/// <summary>A point with a property type Cassandra mapping does not support.</summary>
public sealed record BadReading(Guid DeviceId, string Channel, DateTimeOffset Timestamp, List<int> Samples) : ITimeSeriesPoint<SensorKey>
{
    public SensorKey SeriesKey => new(DeviceId, Channel);
}
