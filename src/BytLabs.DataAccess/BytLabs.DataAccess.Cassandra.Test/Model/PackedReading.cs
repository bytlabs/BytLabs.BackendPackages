using BytLabs.Domain.TimeSeries;

namespace BytLabs.DataAccess.Cassandra.Test.Model;

/// <summary>A point whose values are raw bytes.</summary>
public sealed record PackedReading(
    Guid DeviceId,
    string Channel,
    DateTimeOffset Timestamp,
    byte[] Payload,
    byte[]? Extra = null) : ITimeSeriesPoint<SensorKey>
{
    public SensorKey SeriesKey => new(DeviceId, Channel);
}

/// <summary>A series key with raw bytes, which cannot be a key column.</summary>
public sealed record BytesKey(Guid DeviceId, byte[] Hash);

/// <summary>A point under a <see cref="BytesKey"/>.</summary>
public sealed record BytesKeyReading(Guid DeviceId, byte[] Hash, DateTimeOffset Timestamp, double Reading) : ITimeSeriesPoint<BytesKey>
{
    public BytesKey SeriesKey => new(DeviceId, Hash);
}

/// <summary>A point under a series key that is itself raw bytes.</summary>
public sealed record ScalarBytesKeyReading(byte[] SeriesKey, DateTimeOffset Timestamp, double Reading) : ITimeSeriesPoint<byte[]>;
