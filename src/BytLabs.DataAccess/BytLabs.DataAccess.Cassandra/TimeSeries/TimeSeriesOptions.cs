using System.Linq.Expressions;
using System.Text.RegularExpressions;
using BytLabs.Infrastructure.Exceptions;

namespace BytLabs.DataAccess.Cassandra.TimeSeries;

/// <summary>
/// Storage options of one time series (one table).
/// </summary>
public sealed class TimeSeriesOptions
{
    /// <summary>The table name (<c>[a-z][a-z0-9_]*</c>).</summary>
    public string Table { get; init; } = null!;

    /// <summary>Partition width. Default <see cref="TimeBucket.Day"/>.</summary>
    public TimeBucket Bucket { get; init; } = TimeBucket.Day;

    /// <summary>Retention: when set, every insert is written with this TTL (whole seconds).</summary>
    public TimeSpan? Ttl { get; init; }

    /// <summary>
    /// When set, a <c>null</c> value is not written at all, so no tombstone is made and a row that is
    /// already there keeps its old value. Default <c>false</c>: <c>null</c> overwrites.
    /// Unsafe where a different reading can overwrite a row: see <c>TimeSeriesOptionsBuilder.LeaveNullsUnset</c>.
    /// </summary>
    public bool LeaveNullsUnset { get; init; }

    /// <summary>
    /// Most partitions one <c>QueryRangeAsync</c> call reads before returning (possibly fewer
    /// items, even none, plus a continuation token). Default 48.
    /// </summary>
    public int MaxBucketsPerPage { get; init; } = 48;

    /// <summary>How far back <c>LatestAsync</c> searches at most. Default 30 days.</summary>
    public TimeSpan MaxLookback { get; init; } = TimeSpan.FromDays(30);

    /// <summary>
    /// Optional second clustering column (a member of the point) so that several points in the
    /// same series and millisecond are all kept. Must be deterministic, so retries stay idempotent.
    /// Without it, same-millisecond points are last-write-wins.
    /// </summary>
    public LambdaExpression? Discriminator { get; init; }

    /// <summary>Column-name overrides: point property name → column name.</summary>
    public IReadOnlyDictionary<string, string> ColumnOverrides { get; init; } = new Dictionary<string, string>();
}

/// <summary>
/// Fluent configuration of one time series, used by <c>WithTimeSeries&lt;TPoint,TKey&gt;(ts =&gt; …)</c>.
/// </summary>
/// <typeparam name="TPoint">The point type.</typeparam>
/// <typeparam name="TKey">The series key type.</typeparam>
public sealed class TimeSeriesOptionsBuilder<TPoint, TKey>
{
    internal static readonly Regex ValidName = new("^[a-z][a-z0-9_]*$", RegexOptions.Compiled);

    private string? _table;
    private TimeBucket _bucket = TimeBucket.Day;
    private TimeSpan? _ttl;
    private bool _leaveNullsUnset;
    private int _maxBucketsPerPage = 48;
    private TimeSpan _maxLookback = TimeSpan.FromDays(30);
    private LambdaExpression? _discriminator;
    private readonly Dictionary<string, string> _columns = new(StringComparer.Ordinal);

    /// <summary>Sets the table name (required; <c>[a-z][a-z0-9_]*</c>).</summary>
    public TimeSeriesOptionsBuilder<TPoint, TKey> Table(string name)
    {
        _table = name;
        return this;
    }

    /// <summary>Sets the partition width.</summary>
    public TimeSeriesOptionsBuilder<TPoint, TKey> Bucket(TimeBucket bucket)
    {
        _bucket = bucket;
        return this;
    }

    /// <summary>Sets the retention TTL written with every insert (at least one second).</summary>
    public TimeSeriesOptionsBuilder<TPoint, TKey> Ttl(TimeSpan ttl)
    {
        if (ttl < TimeSpan.FromSeconds(1))
            throw new ArgumentOutOfRangeException(nameof(ttl), ttl, "TTL must be at least one second.");
        _ttl = ttl;
        return this;
    }

    /// <summary>
    /// Leaves <c>null</c> value columns unset instead of writing <c>null</c>, which makes no tombstone.
    /// </summary>
    /// <remarks>
    /// Never use it where a row can be overwritten by a different reading (same key, millisecond and
    /// discriminator): a field the new reading leaves <c>null</c> keeps the old reading's value.
    /// </remarks>
    public TimeSeriesOptionsBuilder<TPoint, TKey> LeaveNullsUnset()
    {
        _leaveNullsUnset = true;
        return this;
    }

    /// <summary>Sets how many partitions one range-query page reads at most.</summary>
    public TimeSeriesOptionsBuilder<TPoint, TKey> MaxBucketsPerPage(int buckets)
    {
        if (buckets < 1)
            throw new ArgumentOutOfRangeException(nameof(buckets), buckets, "MaxBucketsPerPage must be at least 1.");
        _maxBucketsPerPage = buckets;
        return this;
    }

    /// <summary>Sets how far back <c>LatestAsync</c> searches at most.</summary>
    public TimeSeriesOptionsBuilder<TPoint, TKey> MaxLookback(TimeSpan lookback)
    {
        if (lookback <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(lookback), lookback, "MaxLookback must be positive.");
        _maxLookback = lookback;
        return this;
    }

    /// <summary>
    /// Adds a second clustering column so same-millisecond points are all kept. The value must be
    /// deterministic per point (e.g. a device sequence number) so retries stay idempotent.
    /// </summary>
    public TimeSeriesOptionsBuilder<TPoint, TKey> Discriminator<TValue>(Expression<Func<TPoint, TValue>> member)
    {
        _discriminator = member;
        return this;
    }

    /// <summary>Overrides the column name of a point property (default: snake_case of the property name).</summary>
    public TimeSeriesOptionsBuilder<TPoint, TKey> Column<TValue>(Expression<Func<TPoint, TValue>> member, string name)
    {
        _columns[MemberName(member)] = name;
        return this;
    }

    /// <summary>Validates and builds the options.</summary>
    /// <exception cref="InfrastructureException">No table, or an invalid table / column name.</exception>
    public TimeSeriesOptions Build()
    {
        if (string.IsNullOrEmpty(_table))
            throw new InfrastructureException($"Time series '{typeof(TPoint).Name}' needs a table name: call .Table(\"…\").");
        EnsureName(_table, "table");
        foreach (var column in _columns.Values)
            EnsureName(column, "column");

        return new TimeSeriesOptions
        {
            Table = _table,
            Bucket = _bucket,
            Ttl = _ttl,
            LeaveNullsUnset = _leaveNullsUnset,
            MaxBucketsPerPage = _maxBucketsPerPage,
            MaxLookback = _maxLookback,
            Discriminator = _discriminator,
            ColumnOverrides = new Dictionary<string, string>(_columns),
        };
    }

    internal static string MemberName(LambdaExpression expression)
    {
        var body = expression.Body is UnaryExpression { NodeType: ExpressionType.Convert } u ? u.Operand : expression.Body;
        return body is MemberExpression { Member: System.Reflection.PropertyInfo p } m && m.Expression is ParameterExpression
            ? p.Name
            : throw new InfrastructureException($"'{expression}' must select a property of {typeof(TPoint).Name}, e.g. p => p.Sequence.");
    }

    private static void EnsureName(string name, string what)
    {
        if (!ValidName.IsMatch(name) || name.Length > 48)
            throw new InfrastructureException($"'{name}' is not a valid Cassandra {what} name: use [a-z][a-z0-9_]*, at most 48 characters.");
    }
}
