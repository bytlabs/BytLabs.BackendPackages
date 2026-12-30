using BytLabs.DataAccess.Builder;
using BytLabs.DataAccess.Cassandra.Builder;
using BytLabs.DataAccess.Cassandra.Configuration;
using BytLabs.DataAccess.Cassandra.Schema;
using BytLabs.DataAccess.Cassandra.Session;
using BytLabs.DataAccess.Cassandra.Tenancy;
using BytLabs.DataAccess.UnitOfWork;
using BytLabs.Infrastructure.Exceptions;
using BytLabs.Multitenancy;
using GuardClauses;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace BytLabs.DataAccess.Cassandra;

/// <summary>
/// Dependency-injection extensions for the Cassandra / Amazon Keyspaces data-access package.
/// </summary>
public static class ServiceCollectionExtensions
{
    internal const string Provider = "Cassandra";

    /// <summary>Health-check tags of Cassandra sources.</summary>
    public static readonly string[] HealthCheckTags = ["ready", "db", "cassandra"];

    /// <summary>
    /// Adds a named Cassandra / Amazon Keyspaces data source whose configuration binds from
    /// <paramref name="configSection"/>, or <c>DataSources:{name}</c> when that is <c>null</c>.
    /// </summary>
    /// <exception cref="InfrastructureException">The section is missing, or the configuration is invalid.</exception>
    public static CassandraDataSourceBuilder AddCassandra(this IDataAccessBuilder builder, string name, string? configSection = null)
    {
        GuardClause.ArgumentIsNotNull(builder, nameof(builder));
        GuardClause.ArgumentIsNotNull(name, nameof(name));

        var section = DataSourceBuilder.SectionFor(builder.Configuration, name, configSection)
            ?? throw new InfrastructureException(
                $"Configuration section '{DataSourceBuilder.DefaultSectionPath(name, configSection)}' for Cassandra data source '{name}' was not found.");

        var config = section.Get<CassandraDatabaseConfiguration>() ?? new CassandraDatabaseConfiguration();
        return builder.AddCassandra(name, config);
    }

    /// <summary>
    /// Adds a named Cassandra / Amazon Keyspaces data source with an explicit configuration object.
    /// </summary>
    /// <remarks>
    /// The source is never transactional: its writes go out immediately and are not rolled back
    /// with the transactional source. Registers, keyed by <paramref name="name"/>: the configuration,
    /// <see cref="CassandraSessionFactory"/> (one cluster/session per source), <see cref="PreparedStatementCache"/>,
    /// the scoped <see cref="CassandraKeyspaceResolver"/>, <see cref="ICassandraSchemaManager"/> and a no-op
    /// unit of work; a <c>cassandra:{name}</c> health check; a hosted service that starts connecting when the
    /// host starts, without holding the start up or failing it; and, when <c>Schema.CreateIfMissing</c> is set, a
    /// hosted service creating every configured tenant's schema at start.
    /// </remarks>
    /// <exception cref="InfrastructureException"><c>UseTransactions</c> is true, or the tenant/keyspace configuration is invalid.</exception>
    /// <exception cref="NotSupportedException"><c>Auth.Mode</c> is <c>AwsSigV4</c>.</exception>
    public static CassandraDataSourceBuilder AddCassandra(this IDataAccessBuilder builder, string name, CassandraDatabaseConfiguration config)
    {
        GuardClause.ArgumentIsNotNull(builder, nameof(builder));
        GuardClause.ArgumentIsNotNull(name, nameof(name));
        GuardClause.ArgumentIsNotNull(config, nameof(config));

        if (config.UseTransactions)
            throw new InfrastructureException(
                $"Cassandra data source '{name}' cannot be transactional: Cassandra and Amazon Keyspaces have no multi-statement transactions. Set UseTransactions to false.");

        // Fail fast on configuration that can never work (auth mode, contact points, consistency,
        // keyspace names) instead of at the first request.
        new CassandraSessionFactory(config).Dispose();
        CassandraKeyspaceResolver.BuildMap(config);

        builder.RegisterDataSourceCore(new DataSourceDescriptor(name, Provider, false), config);

        var services = builder.Services;
        services.AddKeyedSingleton(name, config);
        services.AddKeyedSingleton(name, (_, _) => new CassandraSessionFactory(config));
        services.AddKeyedSingleton(name, (sp, key) => new PreparedStatementCache(sp.GetRequiredKeyedService<CassandraSessionFactory>(key)));
        services.AddKeyedScoped(name, (sp, _) => new CassandraKeyspaceResolver(config, sp.GetService<ITenantIdProvider>()));
        services.AddKeyedSingleton<ICassandraSchemaManager>(name, (sp, key) => new CassandraSchemaManager(
            config,
            new CassandraKeyspaceResolver(config, null),
            sp.GetRequiredKeyedService<CassandraSessionFactory>(key),
            sp.GetKeyedServices<ITimeSeriesTableDefinition>(key)));

        if (config.Schema.CreateOnFirstUse)
            services.AddKeyedSingleton(name, (sp, key) => new TenantSchemaGate(sp.GetRequiredKeyedService<ICassandraSchemaManager>(key)));

        services.AddKeyedScoped<IDataSourceUnitOfWork>(name, (_, _) => new CassandraUnitOfWork(name));
        services.AddScoped<IDataSourceUnitOfWork>(sp => sp.GetRequiredKeyedService<IDataSourceUnitOfWork>(name));

        builder.ApplySoleSourceAliases(Provider,
            ServiceDescriptor.Singleton(sp => sp.GetRequiredKeyedService<CassandraSessionFactory>(name)),
            ServiceDescriptor.Singleton(sp => sp.GetRequiredKeyedService<ICassandraSchemaManager>(name)));

        services.AddHealthChecks().Add(new HealthCheckRegistration(
            $"cassandra:{name}",
            sp => new CassandraHealthCheck(sp.GetRequiredKeyedService<CassandraSessionFactory>(name)),
            failureStatus: null,
            tags: HealthCheckTags));

        services.AddSingleton<IHostedService>(sp => new CassandraConnectionStarter(
            name,
            sp.GetRequiredKeyedService<CassandraSessionFactory>(name),
            sp.GetRequiredService<ILogger<CassandraConnectionStarter>>()));
        if (config.Schema.CreateIfMissing)
            services.AddSingleton<IHostedService>(sp => new CassandraSchemaInitializer(sp.GetRequiredKeyedService<ICassandraSchemaManager>(name)));

        return new CassandraDataSourceBuilder(builder, name, config);
    }
}

/// <summary>
/// Creates every configured tenant's keyspace and tables when the host starts
/// (<c>Schema.CreateIfMissing</c>; development and tests).
/// </summary>
internal sealed class CassandraSchemaInitializer(ICassandraSchemaManager schema) : IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken) => schema.EnsureAllTenantsAsync(cancellationToken);

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
