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
    /// <c>RequestTimeout</c> holds for each partition read, not for the page; use <paramref name="ct"/> to
    /// limit the whole call.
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

        var (items, next) = await ReadAsync(key, query.From, query.To, query.Order, query.PageSize, token, _options.MaxBucketsPerPage, ct);
        return new TimeSeriesPage<TPoint>(items, next?.Encode());
    }

    /// <inheritdoc />
    /// <remarks>
    /// Can read every partition of <c>MaxLookback</c>, so <c>RequestTimeout</c> holds for each of them and not
    /// for the call; use <paramref name="ct"/> to limit the whole call. Points dated after now, as from a device
    /// whose clock runs ahead, are not returned; <see cref="QueryRangeAsync"/> returns them.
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
            var (items, next) = await ReadAsync(key, from, to, TimeSeriesOrder.NewestFirst, count - result.Count, token, int.MaxValue, ct);
            result.AddRange(items);
            token = next;
        } while (token != null && result.Count < count);

        return result;
    }

    private async Task<(List<TPoint> Items, ContinuationToken? Next)> ReadAsync(
        TKey key, DateTimeOffset from, DateTimeOffset to, TimeSeriesOrder order, int pageSize,
        ContinuationToken? token, int maxBuckets, CancellationToken ct)
    {
        var newestFirst = order == TimeSeriesOrder.NewestFirst;
        from = TimeSeriesTableMap<TPoint, TKey>.NormalizeInclusiveLowerBound(from);
        to = TimeSeriesTableMap<TPoint, TKey>.NormalizeExclusiveUpperBound(to);
        var firstBucket = TimeBucketMath.Floor(from, _options.Bucket);
        var lastBucket = TimeBucketMath.Floor(to.AddMilliseconds(-1), _options.Bucket);
        bool InRange(DateTimeOffset bucket) => bucket >= firstBucket && bucket <= lastBucket;

        var cursor = token?.BucketStart ?? (newestFirst ? lastBucket : firstBucket);
        var paging = token?.PagingBytes;

        ct.ThrowIfCancellationRequested();
        if (_schemaGate != null)
            await _schemaGate.EnsureAsync(_keyspaces.CurrentTenantId(), ct);

        // The first read's also covers connecting and preparing.
        var deadline = _sessions.StartRequest();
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
            deadline = _sessions.StartRequest();
            // At the edges of DateTimeOffset there is no further bucket: the walk is over.
            if (!TimeBucketMath.TryStep(cursor, _options.Bucket, newestFirst ? -1 : 1, out cursor))
                return (items, null);
        }

        return (items, InRange(cursor) ? new ContinuationToken(cursor, null, newestFirst) : null);
    }

    // Not every QueryValidationException: the driver counts the errors of a busy or failing server and of
    // missing rights among them. cassandra:5 answers a paging state it cannot read with a protocol error. A table
    // or keyspace that is not there, as while a tenant is cleared on Amazon Keyspaces, says nothing about the token.
    internal static bool IsRefusedPagingState(Exception ex)
        => ex is ProtocolErrorException
           || (ex is InvalidQueryException
               && !ex.Message.Contains("does not exist", StringComparison.OrdinalIgnoreCase)
               && !ex.Message.Contains("unconfigured table", StringComparison.OrdinalIgnoreCase));

    private string SelectCql(string keyspace, bool newestFirst)
    {
        var keyFilter = string.Join(" AND ", _map.KeyColumns.Select(c => $"{c} = ?"));
        return $"SELECT {_columnList} FROM {keyspace}.{_options.Table} " +
               $"WHERE {keyFilter} AND {TimeSeriesTableMap<TPoint, TKey>.BucketColumn} = ? " +
               $"AND {TimeSeriesTableMap<TPoint, TKey>.TimestampColumn} >= ? AND {TimeSeriesTableMap<TPoint, TKey>.TimestampColumn} < ? " +
               $"ORDER BY {TimeSeriesTableMap<TPoint, TKey>.TimestampColumn} {(newestFirst ? "DESC" : "ASC")}";
    }
}
