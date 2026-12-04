namespace BytLabs.DataAccess.Cassandra.Schema;

/// <summary>
/// A time-series table the schema manager creates in every tenant keyspace.
/// </summary>
public interface ITimeSeriesTableDefinition
{
    /// <summary>The table name.</summary>
    string Table { get; }

    /// <summary>The <c>CREATE TABLE IF NOT EXISTS</c> statement for the table in <paramref name="keyspace"/>.</summary>
    string CreateTableCql(string keyspace);
}
