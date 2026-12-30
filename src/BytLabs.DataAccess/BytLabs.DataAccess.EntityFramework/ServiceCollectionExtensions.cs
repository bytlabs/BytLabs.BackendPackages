using BytLabs.Application.DataAccess;
using BytLabs.DataAccess.Builder;
using BytLabs.DataAccess.EntityFramework.Builder;
using BytLabs.DataAccess.EntityFramework.Configuration;
using BytLabs.Domain.Entities;
using BytLabs.Infrastructure.Exceptions;
using GuardClauses;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace BytLabs.DataAccess.EntityFramework;

/// <summary>
/// Dependency-injection extensions for the Entity Framework data-access package.
/// </summary>
public static class ServiceCollectionExtensions
{
    /// <summary>
    /// Registers the EF database stack: per-tenant DbContext resolution, unit of work,
    /// command transactions (via the base package), and a DbContext health check.
    /// </summary>
    /// <typeparam name="TDbContext">The consumer's DbContext type.</typeparam>
    /// <param name="services">The service collection.</param>
    /// <param name="config">The EF database configuration (tenants + transaction settings).</param>
    /// <param name="configureProvider">
    /// Delegate applying the EF provider using a tenant connection string, e.g.
    /// <c>(options, conn) =&gt; options.UseNpgsql(conn)</c>.
    /// </param>
    /// <exception cref="InfrastructureException">Thrown when <c>UseTransactions</c> is false.</exception>
    /// <remarks>
    /// Equivalent to <c>services.AddDataAccess().AddEntityFramework&lt;TDbContext&gt;("EntityFrameworkDefault", config, configureProvider)</c>.
    /// To register several data sources, use <c>AddDataAccess()</c> directly.
    /// </remarks>
    public static IServiceCollection AddEntityFrameworkDatabase<TDbContext>(
        this IServiceCollection services,
        EfDatabaseConfiguration config,
        Action<DbContextOptionsBuilder, string> configureProvider)
        where TDbContext : DbContext
    {
        GuardClause.ArgumentIsNotNull(config, nameof(config));
        GuardClause.ArgumentIsNotNull(configureProvider, nameof(configureProvider));

        // Marked legacy: an app may also call AddMongoDatabase, as it always could (see DataSourceRegistry.Validate).
        var builder = services.AddDataAccess();
        EfRegistration.AddSource<TDbContext>(builder, DefaultSourceName, config, configureProvider, legacy: true);
        return services;
    }

    /// <summary>
    /// The source name the legacy <see cref="AddEntityFrameworkDatabase{TDbContext}"/> registers under.
    /// </summary>
    public const string DefaultSourceName = "EntityFrameworkDefault";

    /// <summary>
    /// Adds a named Entity Framework data source whose configuration binds from
    /// <paramref name="configSection"/>, or <c>DataSources:{name}</c> when that is <c>null</c>.
    /// </summary>
    /// <typeparam name="TDbContext">The source's DbContext type.</typeparam>
    /// <param name="builder">The data-access builder (from <c>AddDataAccess(configuration)</c>).</param>
    /// <param name="name">The source name; also the key of its keyed services.</param>
    /// <param name="configureProvider">Applies the EF provider for a tenant connection string, e.g. <c>(o, conn) =&gt; o.UseNpgsql(conn)</c>.</param>
    /// <param name="configSection">Section to bind instead of <c>DataSources:{name}</c>, e.g. the legacy <c>EfDatabaseConfiguration</c>.</param>
    /// <exception cref="InfrastructureException">The section is missing, or <c>UseTransactions</c> is false.</exception>
    public static EfDataSourceBuilder<TDbContext> AddEntityFramework<TDbContext>(
        this IDataAccessBuilder builder,
        string name,
        Action<DbContextOptionsBuilder, string> configureProvider,
        string? configSection = null)
        where TDbContext : DbContext
    {
        GuardClause.ArgumentIsNotNull(builder, nameof(builder));
        GuardClause.ArgumentIsNotNull(name, nameof(name));

        var section = DataSourceBuilder.SectionFor(builder.Configuration, name, configSection)
            ?? throw new InfrastructureException(
                $"Configuration section '{DataSourceBuilder.DefaultSectionPath(name, configSection)}' for Entity Framework data source '{name}' was not found.");

        var config = section.Get<EfDatabaseConfiguration>() ?? new EfDatabaseConfiguration();
        return builder.AddEntityFramework<TDbContext>(name, config, configureProvider);
    }

    /// <summary>
    /// Adds a named Entity Framework data source with an explicit configuration object.
    /// </summary>
    /// <remarks>
    /// Registers, keyed by <paramref name="name"/>: the configuration, the per-tenant
    /// <see cref="EfDatabaseFactory{TDbContext}"/>, the scoped <see cref="DbContext"/> /
    /// <typeparamref name="TDbContext"/> and the source's unit of work. While this is the only EF
    /// source, un-keyed <see cref="DbContext"/>, <typeparamref name="TDbContext"/>,
    /// <see cref="EfDatabaseConfiguration"/>, <see cref="EfUnitOfWork"/> and
    /// <see cref="EfDatabaseFactory{TDbContext}"/> aliases are registered too; adding a second EF
    /// source removes them. An EF source is always transactional.
    /// </remarks>
    /// <exception cref="InfrastructureException"><c>UseTransactions</c> is false, or the name is taken.</exception>
    public static EfDataSourceBuilder<TDbContext> AddEntityFramework<TDbContext>(
        this IDataAccessBuilder builder,
        string name,
        EfDatabaseConfiguration config,
        Action<DbContextOptionsBuilder, string> configureProvider)
        where TDbContext : DbContext
        => EfRegistration.AddSource<TDbContext>(builder, name, config, configureProvider);

    /// <summary>
    /// Registers the data-access services for an aggregate root:
    /// <list type="bullet">
    /// <item><description>
    /// <see cref="IRepository{TEntity,TIdentity}"/> (write side) — tracked, audited, domain-event
    /// dispatching; use it in command handlers.
    /// </description></item>
    /// <item><description>
    /// <see cref="IQueryable{TEntity}"/> (read side) — a no-tracking <c>DbSet</c> for the current
    /// tenant's <c>DbContext</c>; use it in query handlers / resolvers.
    /// </description></item>
    /// </list>
    /// </summary>
    /// <remarks>
    /// Binds the aggregate to the single registered Entity Framework data source. With several EF
    /// sources, use <c>AddDataAccess().AddEntityFramework(name, …).WithRepository&lt;…&gt;()</c>.
    /// </remarks>
    /// <exception cref="InfrastructureException">Several Entity Framework data sources are registered.</exception>
    public static IServiceCollection AddEfRepository<TEntity, TIdentity>(this IServiceCollection services)
        where TEntity : class, IAggregateRoot<TIdentity>
    {
        var builder = services.AddDataAccess();
        var sources = builder.Registry.SourcesOf(EfRegistration.Provider);
        if (sources.Count > 1)
            throw new InfrastructureException(
                $"Several Entity Framework data sources are registered; bind '{typeof(TEntity).Name}' with " +
                "AddDataAccess().AddEntityFramework(name, …).WithRepository<…>().");

        var sourceName = sources.Count == 1 ? sources[0].Name : null;
        if (sourceName != null && builder.Registry.FindSourceFor(typeof(TEntity)) == sourceName)
            return services; // already registered; a repeat call was a no-op before data sources existed

        EfRegistration.AddRepository<TEntity, TIdentity>(builder, sourceName);
        return services;
    }
}
