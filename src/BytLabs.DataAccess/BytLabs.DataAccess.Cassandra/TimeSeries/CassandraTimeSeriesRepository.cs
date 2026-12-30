using BytLabs.Application.DataAccess.TimeSeries;
using BytLabs.DataAccess.Cassandra.Configuration;
using BytLabs.DataAccess.Cassandra.Schema;
using BytLabs.DataAccess.Cassandra.Session;
using BytLabs.DataAccess.Cassandra.Tenancy;
using BytLabs.Domain.TimeSeries;
using Cassandra;
using GuardClauses;

namespace BytLabs.DataAccess.Cassandra.TimeSeries;

/// <summary>
/// Cassandra / Amazon Keyspaces implementation of <see cref="ITimeSeriesRepository{TPoint,TSeriesKey}"/>.
/// </summary>
/// <remarks>
/// <list type="bullet">
/// <item><description>Each tenant has its own keyspace, resolved per call from the current tenant;
/// a tenant outside the source's allow-list is rejected, unless the source allows unlisted tenants.</description></item>
/// <item><description>Appends are upserts of <c>(series, bucket, ts[, discriminator])</c>, so retries
/// never duplicate. Timestamps are stored in UTC, truncated to the millisecond.</description></item>
/// <item><description>Writes are sent immediately; they take no part in, and are not rolled back with,
/// the command transaction of a transactional data source.</description></item>
/// <item><description>A row's own expiry is capped at 20 years. Cassandra can also refuse a write that
/// would expire later than it can store: a default <c>cassandra:5</c> refuses one past
/// 2038-01-19.</description></item>
/// </list>
/// </remarks>
public sealed partial class CassandraTimeSeriesRepository<TPoint, TKey> : ITimeSeriesRepository<TPoint, TKey>
    where TPoint : ITimeSeriesPoint<TKey>
{
    /// <summary>The longest TTL Cassandra takes: 20 years of 365 days.</summary>
    private const int MaxTtlSeconds = 630_720_000;

    private readonly CassandraSessionFactory _sessions;
    private readonly PreparedStatementCache _statements;
    private readonly CassandraKeyspaceResolver _keyspaces;
    private readonly TimeSeriesTableMap<TPoint, TKey> _map;
    private readonly TimeSeriesOptions _options;
    private readonly CassandraDatabaseConfiguration _config;
    private readonly string _columnList;
    private readonly string _placeholders;
    private readonly TimeProvider _clock;
    private readonly TenantSchemaGate? _schemaGate;

    /// <summary>Initializes the repository. Internal: <c>WithTimeSeries</c> registers it.</summary>
    internal CassandraTimeSeriesRepository(
        CassandraSessionFactory sessions,
        PreparedStatementCache statements,
        CassandraKeyspaceResolver keyspaces,
        TimeSeriesTableMap<TPoint, TKey> map,
        TimeSeriesOptions options,
        CassandraDatabaseConfiguration config,
        TimeProvider? clock = null,
        TenantSchemaGate? schemaGate = null)
    {
        GuardClause.ArgumentIsNotNull(sessions, nameof(sessions));
        GuardClause.ArgumentIsNotNull(statements, nameof(statements));
        GuardClause.ArgumentIsNotNull(keyspaces, nameof(keyspaces));
        GuardClause.ArgumentIsNotNull(map, nameof(map));
        GuardClause.ArgumentIsNotNull(options, nameof(options));
        GuardClause.ArgumentIsNotNull(config, nameof(config));
        _sessions = sessions;
        _statements = statements;
        _keyspaces = keyspaces;
        _map = map;
        _options = options;
        _config = config;
        _clock = clock ?? TimeProvider.System;
        _schemaGate = schemaGate;
        _columnList = string.Join(", ", map.Columns);
        _placeholders = string.Join(", ", map.Columns.Select(_ => "?"));
    }

    /// <inheritdoc />
    public Task AppendAsync(TPoint point, CancellationToken ct) => AppendAsync(point, expiresAt: null, ct);

    /// <inheritdoc />
    public async Task AppendAsync(TPoint point, DateTimeOffset? expiresAt, CancellationToken ct)
    {
        GuardClause.ArgumentIsNotNull(point!, nameof(point));
        ct.ThrowIfCancellationRequested();

        var ttl = TtlSeconds(expiresAt, _options.Ttl, _clock.GetUtcNow(), out var expired);
        if (expired)
            return;

        // Before the request's time limit starts: making a schema has its own.
        if (_schemaGate != null)
            await _schemaGate.EnsureAsync(_keyspaces.CurrentTenantId(), ct);

        var deadline = _sessions.StartRequest();
        var insert = await _statements.GetAsync(InsertCql(_keyspaces.ResolveCurrent(), ttl.HasValue), deadline, ct);
        var statement = Bind(insert, point, ttl)
            .SetConsistencyLevel(_sessions.Consistency)
            .SetIdempotence(true);
        await ExecuteAsync(statement, deadline, ct);
    }

    /// <inheritdoc />
    public Task AppendBatchAsync(IReadOnlyCollection<TPoint> points, CancellationToken ct)
        => AppendBatchAsync(points, _ => null, ct);

    /// <inheritdoc />
    /// <remarks>
    /// Points are grouped by partition <c>(series, bucket)</c>; each group is sent as unlogged batches
    /// of at most <c>MaxBatchSize</c> statements, with at most <c>MaxConcurrentWrites</c> batches in
    /// flight. If a batch fails, the others still complete and the first failure is rethrown.
    /// <c>RequestTimeout</c> holds for each batch; use <paramref name="ct"/> to limit the whole call.
    /// </remarks>
    public async Task AppendBatchAsync(IReadOnlyCollection<TPoint> points, Func<TPoint, DateTimeOffset?> expiresAt, CancellationToken ct)
    {
        GuardClause.ArgumentIsNotNull(points, nameof(points));
        GuardClause.ArgumentIsNotNull(expiresAt, nameof(expiresAt));
        if (points.Count == 0)
            return;
        ct.ThrowIfCancellationRequested();

        // One "now" for the whole call, so points with the same expiry get the same TTL.
        var now = _clock.GetUtcNow();
        var live = new List<(TPoint Point, int? Ttl)>(points.Count);
        foreach (var point in points)
        {
            var ttl = TtlSeconds(expiresAt(point), _options.Ttl, now, out var expired);
            if (!expired)
                live.Add((point, ttl));
        }

        if (live.Count == 0)
            return;

        if (_schemaGate != null)
            await _schemaGate.EnsureAsync(_keyspaces.CurrentTenantId(), ct);

        var deadline = _sessions.StartRequest();
        var keyspace = _keyspaces.ResolveCurrent();
        var expiring = live.Any(row => row.Ttl.HasValue)
            ? await _statements.GetAsync(InsertCql(keyspace, withTtl: true), deadline, ct)
            : null;
        var lasting = live.Any(row => !row.Ttl.HasValue)
            ? await _statements.GetAsync(InsertCql(keyspace, withTtl: false), deadline, ct)
            : null;
        var maxBatch = Math.Max(1, _config.MaxBatchSize);

        var batches = live
            .GroupBy(row => PartitionOf(row.Point), PartitionComparer.Instance)
            .SelectMany(group => group.Chunk(maxBatch))
            .Select(chunk =>
            {
                var batch = new BatchStatement().SetBatchType(BatchType.Unlogged);
                foreach (var (point, ttl) in chunk)
                    batch.Add(Bind(ttl.HasValue ? expiring! : lasting!, point, ttl));
                batch.SetConsistencyLevel(_sessions.Consistency);
                batch.SetIdempotence(true);
                return batch;
            })
            .ToList();

        var concurrent = Math.Max(1, _config.MaxConcurrentWrites);
        using var gate = new SemaphoreSlim(concurrent);
        var writes = batches.Select(async (batch, index) =>
        {
            await gate.WaitAsync(ct);
            try
            {
                // The first ones have waited for the connection and the prepare; the others for their turn,
                // which does not count.
                await ExecuteAsync(batch, index < concurrent ? deadline : _sessions.StartRequest(), ct);
            }
            finally
            {
                gate.Release();
            }
        }).ToList();

        await Task.WhenAll(writes);
    }

    /// <summary>
    /// The TTL to write one row with, or <c>null</c> for none: the time left until
    /// <paramref name="expiresAt"/> when given, else <paramref name="tableTtl"/>. Whole seconds,
    /// rounded up, at most the most Cassandra takes.
    /// </summary>
    /// <param name="expiresAt">The row's own expiry.</param>
    /// <param name="tableTtl">The series' retention.</param>
    /// <param name="now">The time the expiry is counted from.</param>
    /// <param name="expired">The expiry is not after <paramref name="now"/>: the row must not be written.</param>
    internal static int? TtlSeconds(DateTimeOffset? expiresAt, TimeSpan? tableTtl, DateTimeOffset now, out bool expired)
    {
        expired = expiresAt <= now;
        if (expired || (expiresAt - now ?? tableTtl) is not { } left)
            return null;

        var seconds = left.Ticks / TimeSpan.TicksPerSecond + (left.Ticks % TimeSpan.TicksPerSecond > 0 ? 1 : 0);
        return (int)Math.Min(seconds, MaxTtlSeconds);
    }

    private async Task<RowSet> ExecuteAsync(IStatement statement, Deadline deadline, CancellationToken ct)
        => await CassandraSessionFactory.ExecuteAsync(await _sessions.GetSessionAsync(deadline, ct), statement, deadline, ct);

    private string InsertCql(string keyspace, bool withTtl)
        => $"INSERT INTO {keyspace}.{_options.Table} ({_columnList}) VALUES ({_placeholders})"
           + (withTtl ? " USING TTL ?" : string.Empty);

    private BoundStatement Bind(PreparedStatement insert, TPoint point, int? ttl)
    {
        var values = _map.RowValues(point);
        if (ttl is { } seconds)
            values = values.Append(seconds).ToArray();
        return insert.Bind(values);
    }

    private object?[] PartitionOf(TPoint point)
        => _map.KeyValues(point.SeriesKey)
            .Append(TimeBucketMath.Floor(point.Timestamp, _options.Bucket))
            .ToArray();

    private sealed class PartitionComparer : IEqualityComparer<object?[]>
    {
        public static readonly PartitionComparer Instance = new();

        public bool Equals(object?[]? x, object?[]? y) => x != null && y != null && x.SequenceEqual(y);

        public int GetHashCode(object?[] obj)
        {
            var hash = new HashCode();
            foreach (var value in obj)
                hash.Add(value);
            return hash.ToHashCode();
        }
    }
}
