using BytLabs.Application.DataAccess.TimeSeries;
using BytLabs.DataAccess.Builder;
using BytLabs.DataAccess.Cassandra.Configuration;
using BytLabs.DataAccess.Cassandra.Schema;
using BytLabs.DataAccess.Cassandra.Session;
using BytLabs.DataAccess.Cassandra.Tenancy;
using BytLabs.DataAccess.Cassandra.TimeSeries;
using BytLabs.Domain.TimeSeries;
using GuardClauses;
using Microsoft.Extensions.DependencyInjection;

namespace BytLabs.DataAccess.Cassandra.Builder;

/// <summary>
/// Source builder returned by <c>AddCassandra(name, …)</c>: binds time series to this Cassandra /
/// Amazon Keyspaces data source.
/// </summary>
public sealed class CassandraDataSourceBuilder : DataSourceBuilder
{
    private readonly CassandraDatabaseConfiguration _config;

    internal CassandraDataSourceBuilder(IDataAccessBuilder root, string name, CassandraDatabaseConfiguration config) : base(root, name)
    {
        _config = config;
    }

    /// <summary>
    /// Registers <c>ITimeSeriesRepository&lt;TPoint,TKey&gt;</c> over a table of this source, and adds
    /// the table to the schema the source's <see cref="ICassandraSchemaManager"/> creates per tenant.
    /// </summary>
    /// <param name="configure">Table, bucket, TTL, discriminator, column overrides, read limits.</param>
    /// <exception cref="BytLabs.Infrastructure.Exceptions.InfrastructureException">
    /// The point is already bound to a data source, or it cannot be mapped (reported here, at registration).
    /// </exception>
    public CassandraDataSourceBuilder WithTimeSeries<TPoint, TKey>(Action<TimeSeriesOptionsBuilder<TPoint, TKey>> configure)
        where TPoint : ITimeSeriesPoint<TKey>
    {
        GuardClause.ArgumentIsNotNull(configure, nameof(configure));

        var optionsBuilder = new TimeSeriesOptionsBuilder<TPoint, TKey>();
        configure(optionsBuilder);
        var options = optionsBuilder.Build();
        var map = new TimeSeriesTableMap<TPoint, TKey>(options);

        Registry.BindEntity(typeof(TPoint), Name);

        var name = Name;
        var config = _config;
        Services.AddKeyedSingleton<ITimeSeriesTableDefinition>(name, map);
        Services.AddScoped<ITimeSeriesRepository<TPoint, TKey>>(sp => new CassandraTimeSeriesRepository<TPoint, TKey>(
            sp.GetRequiredKeyedService<CassandraSessionFactory>(name),
            sp.GetRequiredKeyedService<PreparedStatementCache>(name),
            sp.GetRequiredKeyedService<CassandraKeyspaceResolver>(name),
            map,
            options,
            config,
            // Registered only with Schema.CreateOnFirstUse.
            schemaGate: sp.GetKeyedService<TenantSchemaGate>(name)));

        return this;
    }
}
