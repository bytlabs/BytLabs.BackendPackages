namespace BytLabs.DataAccess.Cassandra.TimeSeries;

/// <summary>
/// The width of one time-series partition. Points of a series are partitioned by
/// <c>(series key, bucket)</c>, which bounds partition size.
/// </summary>
public enum TimeBucket
{
    /// <summary>One partition per series per UTC hour (high-frequency series).</summary>
    Hour,

    /// <summary>One partition per series per UTC day (the default).</summary>
    Day,

    /// <summary>One partition per series per UTC calendar month (sparse series).</summary>
    Month
}

/// <summary>
/// Bucket arithmetic, always in UTC.
/// </summary>
public static class TimeBucketMath
{
    /// <summary>The start of the bucket containing <paramref name="value"/>, in UTC.</summary>
    public static DateTimeOffset Floor(DateTimeOffset value, TimeBucket bucket)
    {
        var utc = value.UtcDateTime;
        return bucket switch
        {
            TimeBucket.Hour => new DateTimeOffset(utc.Year, utc.Month, utc.Day, utc.Hour, 0, 0, TimeSpan.Zero),
            TimeBucket.Day => new DateTimeOffset(utc.Year, utc.Month, utc.Day, 0, 0, 0, TimeSpan.Zero),
            TimeBucket.Month => new DateTimeOffset(utc.Year, utc.Month, 1, 0, 0, 0, TimeSpan.Zero),
            _ => throw new ArgumentOutOfRangeException(nameof(bucket), bucket, null)
        };
    }

    /// <summary>The start of the bucket after the one starting at <paramref name="bucketStart"/>.</summary>
    public static DateTimeOffset Next(DateTimeOffset bucketStart, TimeBucket bucket) => Step(bucketStart, bucket, 1);

    /// <summary>The start of the bucket before the one starting at <paramref name="bucketStart"/>.</summary>
    public static DateTimeOffset Previous(DateTimeOffset bucketStart, TimeBucket bucket) => Step(bucketStart, bucket, -1);

    /// <summary>
    /// Steps one bucket forward (<paramref name="direction"/> 1) or back (-1). Returns false when
    /// that would leave the range <see cref="DateTimeOffset"/> can represent.
    /// </summary>
    public static bool TryStep(DateTimeOffset bucketStart, TimeBucket bucket, int direction, out DateTimeOffset next)
    {
        try
        {
            next = Step(bucketStart, bucket, direction);
            return true;
        }
        catch (ArgumentOutOfRangeException)
        {
            next = bucketStart;
            return false;
        }
    }

    private static DateTimeOffset Step(DateTimeOffset bucketStart, TimeBucket bucket, int direction)
    {
        var start = Floor(bucketStart, bucket);
        return bucket switch
        {
            TimeBucket.Hour => start.AddHours(direction),
            TimeBucket.Day => start.AddDays(direction),
            TimeBucket.Month => start.AddMonths(direction),
            _ => throw new ArgumentOutOfRangeException(nameof(bucket), bucket, null)
        };
    }
}
