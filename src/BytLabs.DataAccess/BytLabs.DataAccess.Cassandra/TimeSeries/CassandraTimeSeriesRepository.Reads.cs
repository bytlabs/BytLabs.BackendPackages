using BytLabs.Application.DataAccess.TimeSeries;

namespace BytLabs.DataAccess.Cassandra.TimeSeries;

public sealed partial class CassandraTimeSeriesRepository<TPoint, TKey>
{
    /// <inheritdoc />
    public Task<TimeSeriesPage<TPoint>> QueryRangeAsync(TKey key, TimeSeriesQuery query, CancellationToken ct)
        => throw new NotImplementedException();

    /// <inheritdoc />
    public Task<IReadOnlyList<TPoint>> LatestAsync(TKey key, int count, DateTimeOffset? since, CancellationToken ct)
        => throw new NotImplementedException();
}
