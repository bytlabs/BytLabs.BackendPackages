using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;
using BytLabs.DataAccess.Cassandra.Configuration;
using BytLabs.DataAccess.Cassandra.Schema;
using BytLabs.Domain.TimeSeries;
using BytLabs.Infrastructure.Exceptions;
using Cassandra;
using GuardClauses;

namespace BytLabs.DataAccess.Cassandra.TimeSeries;

/// <summary>
/// Maps a point type to its Cassandra table: <c>PRIMARY KEY ((key columns…, bucket), ts[, discriminator])</c>
/// with <c>CLUSTERING ORDER BY (ts DESC)</c>.
/// </summary>
/// <remarks>
/// <list type="bullet">
/// <item><description>Key columns: the public properties of <typeparamref name="TKey"/>, in declaration
/// order, snake_cased. A scalar key (e.g. <see cref="Guid"/>) becomes one <c>series_key</c> column.</description></item>
/// <item><description><c>bucket timestamp</c> and <c>ts timestamp</c> (UTC, millisecond precision).</description></item>
/// <item><description>Value columns: the other public properties of <typeparamref name="TPoint"/>, except
/// <c>SeriesKey</c>, <c>Timestamp</c>, the discriminator and properties whose column repeats a key column.
/// Only a value column can be a <c>byte[]</c> (<c>blob</c>).</description></item>
/// </list>
/// Points are materialised through the constructor with the most parameters, binding parameters
/// by name (<c>seriesKey</c>, <c>timestamp</c>, or a column); remaining settable value properties are set.
/// Every mapping problem is reported here, at registration, not at query time.
/// </remarks>
public sealed class TimeSeriesTableMap<TPoint, TKey> : ITimeSeriesTableDefinition
    where TPoint : ITimeSeriesPoint<TKey>
{
    internal const string BucketColumn = "bucket";
    internal const string TimestampColumn = "ts";
    internal const string ScalarKeyColumn = "series_key";

    private readonly List<MappedColumn> _keyColumns = new();
    private readonly MappedColumn? _discriminator;
    private readonly List<MappedColumn> _valueColumns = new();
    private readonly Func<Row, TPoint> _materialize;

    /// <summary>
    /// Builds the map.
    /// </summary>
    /// <exception cref="InfrastructureException">A property type has no Cassandra mapping, a column name
    /// is invalid or clashes, or the point cannot be constructed from its columns.</exception>
    public TimeSeriesTableMap(TimeSeriesOptions options)
    {
        GuardClause.ArgumentIsNotNull(options, nameof(options));
        Options = options;

        // Key columns.
        // byte[] counts as a scalar here so that it is refused by name, not read as a type with properties.
        if (TryCqlType(typeof(TKey), out _) || typeof(TKey) == typeof(byte[]))
        {
            _keyColumns.Add(MappedColumn.For(ScalarKeyColumn, typeof(TKey), null, typeof(TKey).Name));
        }
        else
        {
            foreach (var property in PublicProperties(typeof(TKey)))
                _keyColumns.Add(MappedColumn.For(SnakeCase(property.Name), property.PropertyType, property, $"{typeof(TKey).Name}.{property.Name}"));
            if (_keyColumns.Count == 0)
                throw new InfrastructureException($"Series key type {typeof(TKey).Name} has no public properties to use as key columns.");
        }

        var keyNames = new HashSet<string>(_keyColumns.Select(c => c.Name), StringComparer.Ordinal);

        // Discriminator.
        string? discriminatorProperty = null;
        if (options.Discriminator != null)
        {
            discriminatorProperty = TimeSeriesOptionsBuilder<TPoint, TKey>.MemberName(options.Discriminator);
            var property = typeof(TPoint).GetProperty(discriminatorProperty)!;
            _discriminator = MappedColumn.For(ColumnFor(property), property.PropertyType, property, $"{typeof(TPoint).Name}.{property.Name}");
        }

        // Value columns.
        foreach (var property in PublicProperties(typeof(TPoint)))
        {
            if (property.Name is nameof(ITimeSeriesPoint<TKey>.SeriesKey) or nameof(ITimeSeriesPoint<TKey>.Timestamp))
                continue;
            if (property.Name == discriminatorProperty)
                continue;
            var column = ColumnFor(property);
            if (keyNames.Contains(column))
                continue;
            _valueColumns.Add(MappedColumn.For(column, property.PropertyType, property, $"{typeof(TPoint).Name}.{property.Name}", isValue: true));
        }

        var all = Columns;
        var duplicate = all.GroupBy(c => c).FirstOrDefault(g => g.Count() > 1);
        if (duplicate != null)
            throw new InfrastructureException($"Column '{duplicate.Key}' appears more than once in time series '{options.Table}' ({typeof(TPoint).Name}); rename it with .Column(…).");

        _materialize = BuildMaterializer();
    }

    /// <summary>The options the map was built from.</summary>
    public TimeSeriesOptions Options { get; }

    /// <inheritdoc />
    public string Table => Options.Table;

    /// <summary>All columns, in insert order: key columns, bucket, ts, [discriminator], value columns.</summary>
    public IReadOnlyList<string> Columns =>
        _keyColumns.Select(c => c.Name)
            .Append(BucketColumn)
            .Append(TimestampColumn)
            .Concat(_discriminator == null ? [] : [_discriminator.Name])
            .Concat(_valueColumns.Select(c => c.Name))
            .ToList();

    /// <summary>The partition key columns other than <c>bucket</c>.</summary>
    public IReadOnlyList<string> KeyColumns => _keyColumns.Select(c => c.Name).ToList();

    /// <summary>The driver values of the key columns for <paramref name="key"/>.</summary>
    public object?[] KeyValues(TKey key)
    {
        GuardClause.ArgumentIsNotNull(key!, nameof(key));
        return _keyColumns.Select(c => c.ToDb(c.Property == null ? key : c.Property.GetValue(key))).ToArray();
    }

    /// <summary>
    /// The driver values of every column (see <see cref="Columns"/>) for <paramref name="point"/>. With
    /// <see cref="TimeSeriesOptions.LeaveNullsUnset"/>, a <c>null</c> value column is <see cref="Unset.Value"/>.
    /// </summary>
    public object?[] RowValues(TPoint point)
    {
        GuardClause.ArgumentIsNotNull(point!, nameof(point));
        var ts = NormalizeTimestamp(point.Timestamp);
        return KeyValues(point.SeriesKey)
            .Append(TimeBucketMath.Floor(ts, Options.Bucket))
            .Append(ts)
            .Concat(_discriminator == null ? [] : [_discriminator.ToDb(_discriminator.Property!.GetValue(point))])
            .Concat(_valueColumns.Select(c => c.ToDb(c.Property!.GetValue(point))
                ?? (Options.LeaveNullsUnset ? (object)Unset.Value : null)))
            .ToArray();
    }

    /// <summary>The partition's part of <paramref name="rowValues"/> (see <see cref="RowValues"/>): the series key and the bucket.</summary>
    internal object?[] PartitionValues(object?[] rowValues) => rowValues[..(_keyColumns.Count + 1)];

    /// <summary>
    /// The primary key of <paramref name="rowValues"/> (see <see cref="RowValues"/>), equal for two rows exactly when
    /// the server stores them as one. Times count in milliseconds. A partition is told apart by its bytes, so there
    /// 1.0 and 1.00 differ, as 0.0 and -0.0 do everywhere.
    /// </summary>
    internal object?[] StoredKey(object?[] rowValues)
    {
        var key = rowValues[..(_keyColumns.Count + (_discriminator == null ? 2 : 3))];
        for (var i = 0; i < key.Length; i++)
        {
            key[i] = key[i] switch
            {
                DateTimeOffset time => time.ToUnixTimeMilliseconds(),
                double number => BitConverter.DoubleToInt64Bits(number),
                float number => BitConverter.SingleToInt32Bits(number),
                decimal number when i < _keyColumns.Count => (number, number.Scale),
                var other => other
            };
        }

        return key;
    }

    /// <summary>Builds a point from a row selected with every column.</summary>
    public TPoint Materialize(Row row) => _materialize(row);

    /// <summary>The timestamp as stored: UTC, truncated to the millisecond.</summary>
    public static DateTimeOffset NormalizeTimestamp(DateTimeOffset value)
    {
        var ticks = value.UtcTicks;
        return new DateTimeOffset(ticks - ticks % TimeSpan.TicksPerMillisecond, TimeSpan.Zero);
    }

    /// <summary>
    /// An exclusive upper bound in stored precision: UTC, rounded <b>up</b> to the millisecond, so a
    /// point stored truncated just below a sub-millisecond bound is still inside the range.
    /// </summary>
    public static DateTimeOffset NormalizeExclusiveUpperBound(DateTimeOffset value) => RoundUpToMillisecond(value);

    /// <summary>
    /// An inclusive lower bound in stored precision: UTC, rounded <b>up</b> to the millisecond, so a
    /// point stored just below a sub-millisecond bound is not returned.
    /// </summary>
    public static DateTimeOffset NormalizeInclusiveLowerBound(DateTimeOffset value) => RoundUpToMillisecond(value);

    private static DateTimeOffset RoundUpToMillisecond(DateTimeOffset value)
    {
        var truncated = NormalizeTimestamp(value);
        if (truncated.UtcTicks == value.UtcTicks)
            return truncated;
        // Within the last millisecond DateTimeOffset can represent there is no next millisecond;
        // the truncated value is then the closest bound that does not overflow.
        return truncated.UtcTicks > DateTimeOffset.MaxValue.UtcTicks - TimeSpan.TicksPerMillisecond
            ? truncated
            : truncated.AddMilliseconds(1);
    }

    /// <inheritdoc />
    public IReadOnlyList<TimeSeriesColumn> ColumnDefinitions =>
        _keyColumns
            .Append(MappedColumn.Fixed(BucketColumn))
            .Append(MappedColumn.Fixed(TimestampColumn))
            .Concat(_discriminator == null ? [] : [_discriminator])
            .Select(c => new TimeSeriesColumn(c.Name, c.CqlType, true))
            .Concat(_valueColumns.Select(c => new TimeSeriesColumn(c.Name, c.CqlType, false)))
            .ToList();

    /// <inheritdoc />
    public string CreateTableCql(string keyspace, CassandraFlavor flavor)
    {
        var keyNames = string.Join(", ", _keyColumns.Select(c => c.Name));
        var columns = ColumnDefinitions.Select(c => $"{c.Name} {c.CqlType}");

        var clustering = _discriminator == null ? TimestampColumn : $"{TimestampColumn}, {_discriminator.Name}";
        var order = _discriminator == null ? $"{TimestampColumn} DESC" : $"{TimestampColumn} DESC, {_discriminator.Name} ASC";

        return new StringBuilder()
            .Append($"CREATE TABLE IF NOT EXISTS {keyspace}.{Table} (\n")
            .Append($"  {string.Join(", ", columns)},\n")
            .Append($"  PRIMARY KEY (({keyNames}, {BucketColumn}), {clustering})\n")
            .Append($") WITH CLUSTERING ORDER BY ({order})")
            // Keyspaces ignores or refuses a row's TTL unless the table has it switched on.
            .Append(flavor == CassandraFlavor.Keyspaces ? " AND CUSTOM_PROPERTIES = {'ttl':{'status':'enabled'}}" : string.Empty)
            .ToString();
    }

    private string ColumnFor(PropertyInfo property)
        => Options.ColumnOverrides.TryGetValue(property.Name, out var name) ? name : SnakeCase(property.Name);

    private Func<Row, TPoint> BuildMaterializer()
    {
        var keyFactory = BuildKeyFactory();
        var constructor = typeof(TPoint).GetConstructors()
            .OrderByDescending(c => c.GetParameters().Length)
            .FirstOrDefault()
            ?? throw new InfrastructureException($"{typeof(TPoint).Name} has no public constructor.");

        var columnsByProperty = _valueColumns
            .Concat(_discriminator == null ? [] : [_discriminator])
            .ToDictionary(c => c.Property!.Name, StringComparer.OrdinalIgnoreCase);
        var keyByName = _keyColumns.ToDictionary(c => c.Name, StringComparer.OrdinalIgnoreCase);

        var bound = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var binders = new List<Func<Row, object?>>();
        foreach (var parameter in constructor.GetParameters())
        {
            var name = parameter.Name!;
            if (string.Equals(name, nameof(ITimeSeriesPoint<TKey>.SeriesKey), StringComparison.OrdinalIgnoreCase)
                && typeof(TKey).IsAssignableTo(parameter.ParameterType))
            {
                binders.Add(row => keyFactory(row));
            }
            else if (string.Equals(name, nameof(ITimeSeriesPoint<TKey>.Timestamp), StringComparison.OrdinalIgnoreCase))
            {
                var type = parameter.ParameterType;
                binders.Add(row => MappedColumn.FromDb(row.GetValue<DateTimeOffset>(TimestampColumn), type));
            }
            else if (columnsByProperty.TryGetValue(name, out var column) || keyByName.TryGetValue(SnakeCase(name), out column))
            {
                var type = parameter.ParameterType;
                var columnName = column.Name;
                bound.Add(column.Property?.Name ?? name);
                binders.Add(row => MappedColumn.FromDb(row.GetValue<object>(columnName), type));
            }
            else if (parameter.HasDefaultValue)
            {
                var value = parameter.DefaultValue;
                binders.Add(_ => value);
            }
            else
            {
                throw new InfrastructureException(
                    $"Constructor parameter '{name}' of {typeof(TPoint).Name} matches no column of time series '{Options.Table}'.");
            }
        }

        var setters = columnsByProperty.Values
            .Where(c => !bound.Contains(c.Property!.Name) && c.Property!.SetMethod is { IsPublic: true })
            .ToList();

        return row =>
        {
            var point = (TPoint)constructor.Invoke(binders.Select(b => b(row)).ToArray());
            foreach (var column in setters)
                column.Property!.SetValue(point, MappedColumn.FromDb(row.GetValue<object>(column.Name), column.Property.PropertyType));
            return point;
        };
    }

    private Func<Row, TKey> BuildKeyFactory()
    {
        if (_keyColumns.Count == 1 && _keyColumns[0].Property == null)
            return row => (TKey)MappedColumn.FromDb(row.GetValue<object>(ScalarKeyColumn), typeof(TKey))!;

        var constructor = typeof(TKey).GetConstructors().OrderByDescending(c => c.GetParameters().Length).FirstOrDefault()
            ?? throw new InfrastructureException($"{typeof(TKey).Name} has no public constructor.");
        var byProperty = _keyColumns.ToDictionary(c => c.Property!.Name, StringComparer.OrdinalIgnoreCase);
        var bound = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var binders = constructor.GetParameters().Select(p =>
        {
            if (!byProperty.TryGetValue(p.Name!, out var column))
                throw new InfrastructureException($"Constructor parameter '{p.Name}' of {typeof(TKey).Name} matches no key property.");
            bound.Add(column.Property!.Name);
            var type = p.ParameterType;
            return (Func<Row, object?>)(row => MappedColumn.FromDb(row.GetValue<object>(column.Name), type));
        }).ToList();
        var setters = _keyColumns.Where(c => !bound.Contains(c.Property!.Name) && c.Property!.SetMethod is { IsPublic: true }).ToList();

        return row =>
        {
            var key = (TKey)constructor.Invoke(binders.Select(b => b(row)).ToArray());
            foreach (var column in setters)
                column.Property!.SetValue(key, MappedColumn.FromDb(row.GetValue<object>(column.Name), column.Property.PropertyType));
            return key;
        };
    }

    private static IEnumerable<PropertyInfo> PublicProperties(Type type)
        => type.GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Where(p => p.CanRead && p.GetMethod!.IsPublic && p.GetIndexParameters().Length == 0)
            .OrderBy(p => p.MetadataToken);

    internal static string SnakeCase(string name)
    {
        var s = Regex.Replace(name, "([A-Z]+)([A-Z][a-z])", "$1_$2");
        s = Regex.Replace(s, "([a-z0-9])([A-Z])", "$1_$2");
        return s.ToLowerInvariant();
    }

    internal static bool TryCqlType(Type type, out string cqlType)
    {
        var t = Nullable.GetUnderlyingType(type) ?? type;
        cqlType = t switch
        {
            _ when t == typeof(Guid) => "uuid",
            _ when t == typeof(string) => "text",
            _ when t == typeof(int) => "int",
            _ when t == typeof(long) => "bigint",
            _ when t == typeof(double) => "double",
            _ when t == typeof(float) => "float",
            _ when t == typeof(decimal) => "decimal",
            _ when t == typeof(bool) => "boolean",
            _ when t == typeof(DateTimeOffset) || t == typeof(DateTime) => "timestamp",
            _ when t.IsEnum => "text",
            _ => string.Empty
        };
        return cqlType.Length > 0;
    }

    private sealed class MappedColumn
    {
        private MappedColumn(string name, string cqlType, PropertyInfo? property)
        {
            Name = name;
            CqlType = cqlType;
            Property = property;
        }

        public string Name { get; }

        public string CqlType { get; }

        public PropertyInfo? Property { get; }

        public static MappedColumn Fixed(string name) => new(name, "timestamp", null);

        public static MappedColumn For(string name, Type type, PropertyInfo? property, string describedAs, bool isValue = false)
        {
            if (!TryCqlType(type, out var cqlType) && isValue && type == typeof(byte[]))
                cqlType = "blob";
            if (cqlType.Length == 0)
                throw new InfrastructureException(
                    $"Property '{describedAs}' has type {type.Name}, which has no Cassandra column mapping " +
                    "(supported: Guid, string, int, long, double, float, decimal, bool, DateTimeOffset, DateTime, enums, and their nullable forms; byte[] for value columns only).");
            if (!TimeSeriesOptionsBuilder<TPoint, TKey>.ValidName.IsMatch(name))
                throw new InfrastructureException($"Column name '{name}' for '{describedAs}' is not a valid Cassandra identifier.");
            if (property != null && (name == BucketColumn || name == TimestampColumn))
                throw new InfrastructureException($"Property '{describedAs}' maps to the reserved column '{name}'; rename it with .Column(…).");
            return new MappedColumn(name, cqlType, property);
        }

        public object? ToDb(object? value) => value switch
        {
            null => null,
            Enum e => e.ToString(),
            DateTime d => new DateTimeOffset(d.Kind == DateTimeKind.Unspecified ? DateTime.SpecifyKind(d, DateTimeKind.Utc) : d.ToUniversalTime()),
            DateTimeOffset o => o.ToUniversalTime(),
            _ => value
        };

        public static object? FromDb(object? raw, Type target)
        {
            var underlying = Nullable.GetUnderlyingType(target) ?? target;
            if (raw == null)
                return underlying == target && target.IsValueType ? Activator.CreateInstance(target) : null;
            if (underlying.IsEnum)
                return Enum.Parse(underlying, (string)raw);
            if (underlying == typeof(DateTime))
                return raw is DateTimeOffset dto ? dto.UtcDateTime : Convert.ToDateTime(raw);
            if (underlying == typeof(DateTimeOffset))
                return raw is DateTimeOffset o ? o.ToUniversalTime() : new DateTimeOffset((DateTime)raw);
            return underlying.IsInstanceOfType(raw) ? raw : Convert.ChangeType(raw, underlying, System.Globalization.CultureInfo.InvariantCulture);
        }
    }
}
