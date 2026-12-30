using BytLabs.DataAccess.Cassandra.Session;
using Cassandra;
using GuardClauses;

namespace BytLabs.DataAccess.Cassandra.TimeSeries;

public sealed partial class CassandraTimeSeriesRepository<TPoint, TKey>
{
    /// <inheritdoc />
    /// <remarks>
    /// Walks the window's buckets, oldest first, and deletes each in pieces of about <c>MaxRowsPerDelete</c> rows,
    /// reading their times first: Amazon Keyspaces refuses a range delete of more than 1,000 rows. A bucket
    /// without rows costs one read. <c>RequestTimeout</c> holds for each statement, not for the call; use
    /// <paramref name="ct"/> to limit the whole call. Keyspaces deletes a range in the background, so deleted rows
    /// can still be read for a moment. With a discriminator, more rows in one millisecond than Keyspaces takes in
    /// one delete (1,000, the default <c>MaxRowsPerDelete</c>) cannot be deleted there: the call throws, with the
    /// earlier rows of the window already gone.
    /// </remarks>
    /// <exception cref="ArgumentException"><paramref name="from"/> is not before <paramref name="to"/>.</exception>
    public async Task DeleteRangeAsync(TKey key, DateTimeOffset from, DateTimeOffset to, CancellationToken ct)
    {
        GuardClause.ArgumentIsNotNull(key!, nameof(key));
        if (from >= to)
            throw new ArgumentException($"The window is empty: from ({from:O}) must be before to ({to:O}).", nameof(from));
        ct.ThrowIfCancellationRequested();

        from = TimeSeriesTableMap<TPoint, TKey>.NormalizeInclusiveLowerBound(from);
        to = TimeSeriesTableMap<TPoint, TKey>.NormalizeExclusiveUpperBound(to);
        if (from >= to)
            return; // no stored time lies in the window

        if (_schemaGate != null)
            await _schemaGate.EnsureAsync(_keyspaces.CurrentTenantId(), ct);

        // The first statement's also covers connecting and preparing.
        Deadline? first = _sessions.StartRequest();
        var keyspace = _keyspaces.ResolveCurrent();
        var keyValues = _map.KeyValues(key);
        var partition = $"{string.Join(" AND ", _map.KeyColumns.Select(c => $"{c} = ?"))} AND {TimeSeriesTableMap<TPoint, TKey>.BucketColumn} = ?";
        const string ts = TimeSeriesTableMap<TPoint, TKey>.TimestampColumn;
        var table = $"{keyspace}.{_options.Table}";
        var range = $"{partition} AND {ts} >= ? AND {ts} < ?";

        var select = await _statements.GetAsync($"SELECT {ts} FROM {table} WHERE {range} ORDER BY {ts} ASC", first.Value, ct);
        var deleteRange = await _statements.GetAsync($"DELETE FROM {table} WHERE {range}", first.Value, ct);
        var deleteAt = await _statements.GetAsync($"DELETE FROM {table} WHERE {partition} AND {ts} = ?", first.Value, ct);

        Deadline NextDeadline()
        {
            var deadline = first ?? _sessions.StartRequest();
            first = null;
            return deadline;
        }

        IStatement Bind(PreparedStatement statement, DateTimeOffset bucket, params DateTimeOffset[] times)
            => statement.Bind(keyValues.Append(bucket).Concat(times.Cast<object>()).ToArray())
                .SetConsistencyLevel(_sessions.Consistency)
                .SetIdempotence(true);

        var maxRows = _config.MaxRowsPerDelete;
        var bucket = TimeBucketMath.Floor(from, _options.Bucket);
        var lastBucket = TimeBucketMath.Floor(to.AddMilliseconds(-1), _options.Bucket);
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            // No delete reaches past the end of its bucket or of the window, whichever comes first.
            var end = TimeBucketMath.TryStep(bucket, _options.Bucket, 1, out var next) && next < to ? next : to;

            await DeleteBucketAsync(from > bucket ? from : bucket, end, maxRows,
                async (start, stop) =>
                {
                    var times = new List<DateTimeOffset>();
                    byte[]? paging = null;
                    // A page can hold fewer rows than asked for and still have more to come.
                    do
                    {
                        var statement = Bind(select, bucket, start, stop)
                            .SetPageSize(maxRows - times.Count)
                            .SetAutoPage(false);
                        if (paging != null)
                            statement.SetPagingState(paging);

                        var rows = await ExecuteAsync(statement, NextDeadline(), ct);
                        times.AddRange(rows.Select(row => row.GetValue<DateTimeOffset>(ts)));
                        paging = rows.PagingState;
                    } while (paging != null && times.Count < maxRows);

                    return times;
                },
                (start, stop) => DeletePieceAsync(start, stop,
                    (partStart, partStop) => ExecuteAsync(Bind(deleteRange, bucket, partStart, partStop), NextDeadline(), ct)),
                at => ExecuteAsync(Bind(deleteAt, bucket, at), NextDeadline(), ct));

            if (bucket >= lastBucket)
                return;
            bucket = next;
        }
    }

    /// <summary>
    /// Deletes the rows of one bucket in <c>[cursor, end)</c>, in pieces of about <paramref name="maxRows"/>.
    /// The cursor only goes forward, so it does not matter whether deleted rows can still be read.
    /// </summary>
    /// <param name="cursor">The first time to delete.</param>
    /// <param name="end">The first time to keep.</param>
    /// <param name="maxRows">How many rows <paramref name="readTimes"/> returns at most.</param>
    /// <param name="readTimes">The times of the first rows of a span, oldest first.</param>
    /// <param name="deleteRange">Deletes a half-open span.</param>
    /// <param name="deleteAt">Deletes every row of one time.</param>
    internal static async Task DeleteBucketAsync(DateTimeOffset cursor, DateTimeOffset end, int maxRows,
        Func<DateTimeOffset, DateTimeOffset, Task<IReadOnlyList<DateTimeOffset>>> readTimes,
        Func<DateTimeOffset, DateTimeOffset, Task> deleteRange,
        Func<DateTimeOffset, Task> deleteAt)
    {
        while (cursor < end)
        {
            var times = await readTimes(cursor, end);
            if (times.Count == 0)
                return;

            if (times.Count < maxRows)
            {
                await deleteRange(cursor, end);
                return;
            }

            var last = times[^1];
            if (last > times[0])
            {
                // There can be more rows at the last time: it starts the next piece.
                await deleteRange(cursor, last);
                cursor = last;
            }
            else
            {
                await deleteAt(last);
                cursor = last.AddMilliseconds(1);
            }
        }
    }

    /// <summary>
    /// Deletes <c>[from, to)</c>. Refused as holding too many rows, which rows that arrived since they were
    /// counted can cause, the span is cut in half and each half deleted, down to 1 ms.
    /// </summary>
    internal static async Task DeletePieceAsync(DateTimeOffset from, DateTimeOffset to, Func<DateTimeOffset, DateTimeOffset, Task> delete)
    {
        var milliseconds = (to - from).Ticks / TimeSpan.TicksPerMillisecond;
        try
        {
            await delete(from, to);
        }
        catch (InvalidQueryException e) when (milliseconds > 1
            && e.Message.Contains("Range delete requests are limited in the amount of items", StringComparison.OrdinalIgnoreCase))
        {
            var middle = from.AddMilliseconds(milliseconds / 2);
            await DeletePieceAsync(from, middle, delete);
            await DeletePieceAsync(middle, to, delete);
        }
    }
}
