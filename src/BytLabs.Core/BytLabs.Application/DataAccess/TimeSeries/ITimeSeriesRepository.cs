using BytLabs.Domain.TimeSeries;

namespace BytLabs.Application.DataAccess.TimeSeries;

/// <summary>
/// Store-agnostic repository for append-mostly time-series data (telemetry, sensor readings).
/// </summary>
/// <typeparam name="TPoint">The point type.</typeparam>
/// <typeparam name="TSeriesKey">The type identifying one series.</typeparam>
/// <remarks>
/// Every read requires a series key and a bounded time window, so no call can turn into an
/// unbounded or filtering scan. Appends are idempotent: writing the same point again overwrites
/// the same row instead of adding a duplicate, so retries are safe.
/// <para>
/// A time-series repository does not take part in the command transaction. Its writes are sent
/// immediately and are <b>not</b> rolled back when a transactional data source rolls back.
/// </para>
/// <para>
/// Any call can throw <c>DataSourceUnavailableException</c> (an <c>InfrastructureException</c> of
/// BytLabs.Infrastructure) when the store cannot be reached, and <see cref="TimeoutException"/> when the store did
/// not answer in time. The same call can succeed later.
/// </para>
/// </remarks>
public interface ITimeSeriesRepository<TPoint, TSeriesKey>
    where TPoint : ITimeSeriesPoint<TSeriesKey>
{
    /// <summary>
    /// Appends one point. Re-appending the same point (same series and timestamp) is an upsert.
    /// </summary>
    /// <remarks>
    /// An append that was cancelled or ran out of time can still be stored a little later: the store may already
    /// have the request. Append the point again to be sure that it is there.
    /// </remarks>
    Task AppendAsync(TPoint point, CancellationToken ct);

    /// <summary>
    /// Appends several points, possibly spanning several series. Idempotent like
    /// <see cref="AppendAsync(TPoint,CancellationToken)"/>. The batch is not atomic: on failure some points may already be stored.
    /// </summary>
    /// <remarks>
    /// Of several points of the collection that are the same row (same series and timestamp), the last one is stored.
    /// A batch that was cancelled or ran out of time can still be stored a little later, in whole or in part: the
    /// store may already have the requests. Append it again to be sure that every point is there.
    /// </remarks>
    Task AppendBatchAsync(IReadOnlyCollection<TPoint> points, CancellationToken ct);

    /// <summary>
    /// Like <see cref="AppendAsync(TPoint,CancellationToken)"/>, for a point that is kept only until
    /// <paramref name="expiresAt"/>.
    /// </summary>
    /// <remarks>
    /// <c>null</c> means no expiry given: the series' configured retention applies, if it has one. A
    /// point whose expiry is now or past is not written, and a stored copy of it is left as it is.
    /// The time left is counted in whole seconds, rounded up, and the store may cap it. A store may also
    /// have a latest date it can keep a row until; the write then fails, and in a batch other rows may
    /// already be stored.
    /// </remarks>
    Task AppendAsync(TPoint point, DateTimeOffset? expiresAt, CancellationToken ct);

    /// <summary>
    /// Like <see cref="AppendBatchAsync(IReadOnlyCollection{TPoint},CancellationToken)"/>, with an
    /// expiry per point, as in <see cref="AppendAsync(TPoint,DateTimeOffset?,CancellationToken)"/>.
    /// </summary>
    Task AppendBatchAsync(IReadOnlyCollection<TPoint> points, Func<TPoint, DateTimeOffset?> expiresAt, CancellationToken ct);

    /// <summary>
    /// Reads one page of points of a series in the half-open window <c>[From, To)</c>.
    /// </summary>
    /// <remarks>
    /// Keep calling with the returned <see cref="TimeSeriesPage{TPoint}.ContinuationToken"/> while
    /// <see cref="TimeSeriesPage{TPoint}.HasMore"/> is true. A page may hold fewer items than asked
    /// for — even none — and still have more to come.
    /// </remarks>
    Task<TimeSeriesPage<TPoint>> QueryRangeAsync(TSeriesKey key, TimeSeriesQuery query, CancellationToken ct);

    /// <summary>
    /// Deletes the points of a series in the half-open window <c>[from, to)</c>. They cannot be brought back.
    /// </summary>
    /// <remarks>
    /// The delete is not atomic: on failure or cancellation some points may already be gone, and a delete that was
    /// cancelled or ran out of time can still remove more a little later. Calling again with the same window is safe.
    /// A store may apply it in the background, so that a read right after still returns some of the points, and
    /// points written into the window while it runs may or may not be deleted.
    /// </remarks>
    /// <exception cref="ArgumentException"><paramref name="from"/> is not before <paramref name="to"/>.</exception>
    Task DeleteRangeAsync(TSeriesKey key, DateTimeOffset from, DateTimeOffset to, CancellationToken ct);

    /// <summary>
    /// Returns up to <paramref name="count"/> newest points of a series, newest first.
    /// </summary>
    /// <remarks>
    /// Searches back at most the series' configured maximum look-back, or only to
    /// <paramref name="since"/> when that is later; returns fewer than <paramref name="count"/>
    /// rather than scanning further. Points dated after now are not returned.
    /// </remarks>
    Task<IReadOnlyList<TPoint>> LatestAsync(TSeriesKey key, int count, DateTimeOffset? since, CancellationToken ct);
}
