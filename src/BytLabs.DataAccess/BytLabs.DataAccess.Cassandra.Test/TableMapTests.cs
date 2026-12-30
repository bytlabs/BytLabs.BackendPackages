using BytLabs.DataAccess.Cassandra.Configuration;
using BytLabs.DataAccess.Cassandra.Schema;
using BytLabs.DataAccess.Cassandra.Test.Model;
using BytLabs.DataAccess.Cassandra.TimeSeries;
using BytLabs.Domain.TimeSeries;
using BytLabs.Infrastructure.Exceptions;
using FluentAssertions;

namespace BytLabs.DataAccess.Cassandra.Test;

public class TableMapTests
{
    private static TimeSeriesTableMap<SensorReading, SensorKey> Map(Action<TimeSeriesOptionsBuilder<SensorReading, SensorKey>>? configure = null)
    {
        var builder = new TimeSeriesOptionsBuilder<SensorReading, SensorKey>().Table("sensor_readings");
        configure?.Invoke(builder);
        return new TimeSeriesTableMap<SensorReading, SensorKey>(builder.Build());
    }

    [Fact]
    public void Table_cql_matches_physical_model()
        => Map().CreateTableCql("ks", CassandraFlavor.Cassandra).Should()
            .Contain("CREATE TABLE IF NOT EXISTS ks.sensor_readings")
            .And.Contain("PRIMARY KEY ((device_id, channel, bucket), ts)")
            .And.Contain("CLUSTERING ORDER BY (ts DESC)");

    [Fact]
    public void Discriminator_adds_clustering_column()
        => Map(b => b.Discriminator(p => p.Sequence)).CreateTableCql("ks", CassandraFlavor.Cassandra).Should()
            .Contain("PRIMARY KEY ((device_id, channel, bucket), ts, sequence)")
            .And.Contain("CLUSTERING ORDER BY (ts DESC, sequence ASC)");

    private sealed record OddKey(double Number, decimal Amount, DateTimeOffset Since);

    private sealed record OddReading(OddKey SeriesKey, DateTimeOffset Timestamp, decimal Step) : ITimeSeriesPoint<OddKey>;

    [Fact]
    public void The_stored_key_is_equal_for_rows_the_server_stores_as_one_and_only_then()
    {
        var map = new TimeSeriesTableMap<OddReading, OddKey>(
            new TimeSeriesOptionsBuilder<OddReading, OddKey>().Table("odd").Discriminator(p => p.Step).Build());
        var at = new DateTimeOffset(2026, 4, 1, 10, 0, 0, TimeSpan.Zero);
        var key = new OddKey(0.0, 1.0m, at);
        var point = new OddReading(key, at, 1.0m);
        object?[] Stored(OddReading p) => map.StoredKey(map.RowValues(p));

        // Below the millisecond, or in another offset; and 1.0 = 1.00 inside a partition.
        Stored(point with { Timestamp = at.AddTicks(9).ToOffset(TimeSpan.FromHours(5)) }).Should().Equal(Stored(point));
        Stored(point with { SeriesKey = key with { Since = at.AddTicks(9) } }).Should().Equal(Stored(point));
        Stored(point with { Step = 1.00m }).Should().Equal(Stored(point));

        // A partition is told apart by its bytes, where .NET says "equal".
        Stored(point with { SeriesKey = key with { Number = -0.0 } }).Should().NotEqual(Stored(point));
        Stored(point with { SeriesKey = key with { Amount = 1.00m } }).Should().NotEqual(Stored(point));
        Stored(point with { Timestamp = at.AddMilliseconds(1) }).Should().NotEqual(Stored(point));
        Stored(point with { Step = 2m }).Should().NotEqual(Stored(point));
    }

    [Fact]
    public void Point_property_matching_key_column_is_not_duplicated()
    {
        var map = Map();
        map.Columns.Count(c => c == "device_id").Should().Be(1);
        map.Columns.Should().Equal("device_id", "channel", "bucket", "ts", "reading", "sequence", "quality", "counter");
        map.CreateTableCql("ks", CassandraFlavor.Cassandra).Should().Contain("reading double").And.Contain("quality text").And.Contain("counter bigint");
    }

    [Fact]
    public void Keyspaces_tables_have_ttl_enabled()
    {
        Map().CreateTableCql("ks", CassandraFlavor.Keyspaces).Should()
            .EndWith("AND CUSTOM_PROPERTIES = {'ttl':{'status':'enabled'}}");
        Map().CreateTableCql("ks", CassandraFlavor.Cassandra).Should().NotContain("CUSTOM_PROPERTIES");
    }

    [Fact]
    public void Column_definitions_name_the_types_and_the_primary_key()
        => Map(b => b.Discriminator(p => p.Sequence)).ColumnDefinitions.Should().Equal(
            new TimeSeriesColumn("device_id", "uuid", true),
            new TimeSeriesColumn("channel", "text", true),
            new TimeSeriesColumn("bucket", "timestamp", true),
            new TimeSeriesColumn("ts", "timestamp", true),
            new TimeSeriesColumn("sequence", "int", true),
            new TimeSeriesColumn("reading", "double", false),
            new TimeSeriesColumn("quality", "text", false),
            new TimeSeriesColumn("counter", "bigint", false));

    [Fact]
    public void Column_override_renames_value_column()
        => Map(b => b.Column(p => p.Reading, "celsius")).Columns.Should().Contain("celsius").And.NotContain("reading");

    [Fact]
    public void Unsupported_property_type_throws_naming_property()
        => FluentActions.Invoking(() => new TimeSeriesTableMap<BadReading, SensorKey>(
                new TimeSeriesOptionsBuilder<BadReading, SensorKey>().Table("bad").Build()))
            .Should().Throw<InfrastructureException>().WithMessage("*Samples*");

    [Fact]
    public void Byte_array_maps_to_blob()
        => new TimeSeriesTableMap<PackedReading, SensorKey>(new TimeSeriesOptionsBuilder<PackedReading, SensorKey>().Table("packed").Build())
            .CreateTableCql("ks", CassandraFlavor.Cassandra).Should().Contain("payload blob").And.Contain("extra blob");

    [Fact]
    public void Byte_array_in_key_type_throws_naming_property()
        => FluentActions.Invoking(() => new TimeSeriesTableMap<BytesKeyReading, BytesKey>(
                new TimeSeriesOptionsBuilder<BytesKeyReading, BytesKey>().Table("bad").Build()))
            .Should().Throw<InfrastructureException>().WithMessage("*'BytesKey.Hash'*");

    [Fact]
    public void Byte_array_as_the_key_throws()
        => FluentActions.Invoking(() => new TimeSeriesTableMap<ScalarBytesKeyReading, byte[]>(
                new TimeSeriesOptionsBuilder<ScalarBytesKeyReading, byte[]>().Table("bad").Build()))
            .Should().Throw<InfrastructureException>().WithMessage("*'Byte[]'*");

    [Fact]
    public void Byte_array_as_discriminator_throws_naming_property()
        => FluentActions.Invoking(() => new TimeSeriesTableMap<PackedReading, SensorKey>(
                new TimeSeriesOptionsBuilder<PackedReading, SensorKey>().Table("bad").Discriminator(p => p.Payload).Build()))
            .Should().Throw<InfrastructureException>().WithMessage("*'PackedReading.Payload'*");

    [Fact]
    public void Invalid_table_name_throws()
        => FluentActions.Invoking(() => new TimeSeriesOptionsBuilder<SensorReading, SensorKey>().Table("Sensor-Readings").Build())
            .Should().Throw<InfrastructureException>();

    [Fact]
    public void Timestamp_is_truncated_to_utc_millisecond()
    {
        var map = Map();
        var ts = new DateTimeOffset(2026, 3, 15, 10, 0, 0, TimeSpan.FromHours(2)).AddTicks(1234567);
        var values = map.RowValues(new SensorReading(Guid.NewGuid(), "temp", ts, 1.5));

        var stored = (DateTimeOffset)values[map.Columns.ToList().IndexOf("ts")]!;
        stored.Should().Be(new DateTimeOffset(2026, 3, 15, 8, 0, 0, 123, TimeSpan.Zero));
        stored.Offset.Should().Be(TimeSpan.Zero);
        values[map.Columns.ToList().IndexOf("bucket")].Should().Be(new DateTimeOffset(2026, 3, 15, 0, 0, 0, TimeSpan.Zero));
        values[map.Columns.ToList().IndexOf("quality")].Should().Be("Good");
    }

    [Fact]
    public void KeyValues_follow_key_declaration_order()
    {
        var id = Guid.NewGuid();
        Map().KeyValues(new SensorKey(id, "temp")).Should().Equal(id, "temp");
    }
}
