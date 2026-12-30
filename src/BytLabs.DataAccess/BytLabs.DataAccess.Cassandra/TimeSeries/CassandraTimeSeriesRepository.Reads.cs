using BytLabs.Application.DataAccess.TimeSeries;
using BytLabs.DataAccess.Cassandra.Session;
using Cassandra;
using GuardClauses;

namespace BytLabs.DataAccess.Cassandra.TimeSeries;

public sealed partial class CassandraTimeSeriesRepository<TPoint, TKey>
{
    /// <inheritdoc />
    /// <remarks>
    /// Walks the series' buckets in query order (newest→oldest for <see cref="TimeSeriesOrder.NewestFirst"/>),
    /// reading at most <c>MaxBucketsPerPage</c> partitions per call. When that limit is reached before
    /// the page is full, the page is returned as is — possibly empty — with a continuation token.
    /// <c>RequestTimeout</c> holds for the page, all its partitions together.
    /// </remarks>
    /// <exception cref="ArgumentException">The window is empty or the continuation token is malformed.</exception>
    /// <exception cref="ArgumentOutOfRangeException">The page size is outside 1..5000.</exception>
    public async Task<TimeSeriesPage<TPoint>> QueryRangeAsync(TKey key, TimeSeriesQuery query, CancellationToken ct)
    {
        GuardClause.ArgumentIsNotNull(key!, nameof(key));
        GuardClause.ArgumentIsNotNull(query, nameof(query));
        query.Validate();
        var token = query.ContinuationToken == null
            ? null
            : ContinuationToken.Decode(query.ContinuationToken, query.Order == TimeSeriesOrder.NewestFirst);

        var (items, next) = await ReadAsync(key, query.From, query.To, query.Order, query.PageSize, token, _options.MaxBucketsPerPage, _sessions.StartRequest(), ct);
        return new TimeSeriesPage<TPoint>(items, next?.Encode());
    }

    /// <inheritdoc />
    /// <remarks>
    /// Can read every partition of <c>MaxLookback</c>, so <c>RequestTimeout</c> holds for each of them and not
    /// for the call; use <paramref name="ct"/> to limit the whole call.
    /// </remarks>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="count"/> is outside 1..5000.</exception>
    public async Task<IReadOnlyList<TPoint>> LatestAsync(TKey key, int count, DateTimeOffset? since, CancellationToken ct)
    {
        GuardClause.ArgumentIsNotNull(key!, nameof(key));
        if (count < 1 || count > TimeSeriesQuery.MaxPageSize)
            throw new ArgumentOutOfRangeException(nameof(count), count, $"count must be between 1 and {TimeSeriesQuery.MaxPageSize}.");

        var now = DateTimeOffset.UtcNow;
        var lookbackStart = now - _options.MaxLookback;
        var from = since is { } s && s > lookbackStart ? s : lookbackStart;
        var to = now.AddMilliseconds(1);
        if (from >= to)
            return [];

        // Bounded by MaxLookback, not by MaxBucketsPerPage.
        var result = new List<TPoint>(count);
        ContinuationToken? token = null;
        do
        {
            var (items, next) = await ReadAsync(key, from, to, TimeSeriesOrder.NewestFirst, count - result.Count, token, int.MaxValue, null, ct);
            result.AddRange(items);
            token = next;
        } while (token != null && result.Count < count);

        return result;
    }

    /// <param name="key">The series.</param>
    /// <param name="from">Start of the window, inclusive.</param>
    /// <param name="to">End of the window, exclusive.</param>
    /// <param name="order">The order to read in.</param>
    /// <param name="pageSize">The most points to return.</param>
    /// <param name="token">Where to go on from.</param>
    /// <param name="maxBuckets">The most partitions to read.</param>
    /// <param name="page">The deadline of all reads together; <c>null</c> gives each read its own.</param>
    /// <param name="ct">Ends the wait.</param>
    private async Task<(List<TPoint> Items, ContinuationToken? Next)> ReadAsync(
        TKey key, DateTimeOffset from, DateTimeOffset to, TimeSeriesOrder order, int pageSize,
        ContinuationToken? token, int maxBuckets, Deadline? page, CancellationToken ct)
    {
        var newestFirst = order == TimeSeriesOrder.NewestFirst;
        from = TimeSeriesTableMap<TPoint, TKey>.NormalizeInclusiveLowerBound(from);
        to = TimeSeriesTableMap<TPoint, TKey>.NormalizeExclusiveUpperBound(to);
        var firstBucket = TimeBucketMath.Floor(from, _options.Bucket);
        var lastBucket = TimeBucketMath.Floor(to.AddMilliseconds(-1), _options.Bucket);
        bool InRange(DateTimeOffset bucket) => bucket >= firstBucket && bucket <= lastBucket;

        var cursor = token?.BucketStart ?? (newestFirst ? lastBucket : firstBucket);
        var paging = token?.PagingBytes;

        var deadline = page ?? _sessions.StartRequest();
        var select = await _statements.GetAsync(SelectCql(_keyspaces.ResolveCurrent(), newestFirst), deadline, ct);
        var keyValues = _map.KeyValues(key);
        var fromValue = from;
        var toValue = to;

        var items = new List<TPoint>();
        var scanned = 0;
        while (items.Count < pageSize && InRange(cursor) && scanned < maxBuckets)
        {
            ct.ThrowIfCancellationRequested();
            var statement = select.Bind(keyValues.Append(cursor).Append(fromValue).Append(toValue).ToArray())
                .SetConsistencyLevel(_sessions.Consistency)
                .SetPageSize(pageSize - items.Count)
                .SetAutoPage(false)
                .SetIdempotence(true);
            if (paging != null)
                statement.SetPagingState(paging);

            RowSet rows;
            try
            {
                rows = await ExecuteAsync(statement, deadline, ct);
            }
            catch (Exception ex) when (paging != null && IsRefusedPagingState(ex))
            {
                // The paging state came from the caller's token and the server refused it: the
                // token was tampered with or belongs to another query. That is bad input, not a fault.
                throw new ArgumentException("Invalid continuation token.", nameof(token), ex);
            }
            items.AddRange(rows.Select(_map.Materialize));

            if (rows.PagingState != null)
                return (items, new ContinuationToken(cursor, ContinuationToken.EncodePaging(rows.PagingState), newestFirst)); // same bucket continues

            paging = null;
            scanned++;
            deadline = page ?? _sessions.StartRequest();
            // At the edges of DateTimeOffset there is no further bucket: the walk is over.
            if (!TimeBucketMath.TryStep(cursor, _options.Bucket, newestFirst ? -1 : 1, out cursor))
                return (items, null);
        }

        return (items, InRange(cursor) ? new ContinuationToken(cursor, null, newestFirst) : null);
    }

    // Not every QueryValidationException: the driver counts the errors of a busy or failing server among them.
    internal static bool IsRefusedPagingState(Exception ex)
        => ex is QueryValidationException and not (QueryExecutionException or OverloadedException or IsBootstrappingException);

    private string SelectCql(string keyspace, bool newestFirst)
    {
        var keyFilter = string.Join(" AND ", _map.KeyColumns.Select(c => $"{c} = ?"));
        return $"SELECT {_columnList} FROM {keyspace}.{_options.Table} " +
               $"WHERE {keyFilter} AND {TimeSeriesTableMap<TPoint, TKey>.BucketColumn} = ? " +
               $"AND {TimeSeriesTableMap<TPoint, TKey>.TimestampColumn} >= ? AND {TimeSeriesTableMap<TPoint, TKey>.TimestampColumn} < ? " +
               $"ORDER BY {TimeSeriesTableMap<TPoint, TKey>.TimestampColumn} {(newestFirst ? "DESC" : "ASC")}";
    }
}
