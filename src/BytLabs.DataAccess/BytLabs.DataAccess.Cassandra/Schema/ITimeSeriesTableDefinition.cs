using BytLabs.DataAccess.Cassandra.Configuration;

namespace BytLabs.DataAccess.Cassandra.Schema;

/// <summary>
/// A time-series table the schema manager creates in every tenant keyspace.
/// </summary>
public interface ITimeSeriesTableDefinition
{
    /// <summary>The table name.</summary>
    string Table { get; }

    /// <summary>The table's columns: the primary key columns, then the value columns.</summary>
    IReadOnlyList<TimeSeriesColumn> ColumnDefinitions { get; }

    /// <summary>
    /// The <c>CREATE TABLE IF NOT EXISTS</c> statement for the table in <paramref name="keyspace"/>.
    /// On <see cref="CassandraFlavor.Keyspaces"/> it switches TTL on for the table.
    /// </summary>
    string CreateTableCql(string keyspace, CassandraFlavor flavor);
}

/// <summary>
/// One column of a time-series table.
/// </summary>
/// <param name="Name">The column name.</param>
/// <param name="CqlType">The CQL type, e.g. <c>text</c>.</param>
/// <param name="IsPrimaryKey">Whether the column is part of the primary key (partition or clustering).</param>
public sealed record TimeSeriesColumn(string Name, string CqlType, bool IsPrimaryKey);
