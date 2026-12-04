using BytLabs.Application.DataAccess;
using BytLabs.DataAccess.Builder;
using BytLabs.DataAccess.Decorators;
using BytLabs.DataAccess.DomainEvents;
using BytLabs.DataAccess.UnitOfWork;
using BytLabs.Domain.Entities;
using GuardClauses;
using System.ComponentModel;

using MediatR;

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace BytLabs.DataAccess
{
    /// <summary>
    /// Provides extension methods for configuring database-related services in the dependency injection container.
    /// </summary>
    public static class ServiceCollectionExtensions
    {
        /// <summary>
        /// Starts (or continues) the fluent data-access registration: named data sources, each with
        /// its own configuration and unit of work, and repositories bound to one of them.
        /// </summary>
        /// <param name="services">The service collection.</param>
        /// <param name="configuration">
        /// Configuration sources bind from (<c>DataSources:{name}</c> by default). Optional when every
        /// source is given its configuration object directly.
        /// </param>
        /// <returns>The root builder. Calling this again returns a builder over the same registry.</returns>
        public static IDataAccessBuilder AddDataAccess(this IServiceCollection services, IConfiguration? configuration = null)
        {
            GuardClause.ArgumentIsNotNull(services, nameof(services));

            var registry = services
                .Where(d => !d.IsKeyedService && d.ServiceType == typeof(DataSourceRegistry))
                .Select(d => d.ImplementationInstance)
                .OfType<DataSourceRegistry>()
                .FirstOrDefault();

            if (registry == null)
            {
                registry = new DataSourceRegistry();
                services.AddSingleton(registry);
            }

            registry.Configuration ??= configuration;
            return new DataAccessBuilder(services, configuration ?? registry.Configuration, registry);
        }

        /// <summary>
        /// Configures a repository to publish domain events when aggregates are modified.
        /// </summary>
        /// <typeparam name="TAggregateRoot">The type of aggregate root entity.</typeparam>
        /// <typeparam name="TIdentity">The type of the aggregate's identifier.</typeparam>
        /// <param name="services">The service collection to add the decorator to.</param>
        /// <returns>The service collection for chaining.</returns>
        /// <remarks>
        /// This method should be called by database implementation libraries when registering
        /// repositories that implement IRepository{TEntity, TIdentity}. It ensures that:
        /// - Domain events are automatically published when aggregates are modified
        /// - Event handling follows the proper order of operations
        /// - Events are published only after successful persistence
        /// </remarks>
        public static IServiceCollection AddDomainEventsDecorator<TAggregateRoot, TIdentity>(this IServiceCollection services)
            where TAggregateRoot : IAggregateRoot<TIdentity>
        {
            services.Decorate<IRepository<TAggregateRoot, TIdentity>, DomainEventDispatcherDecorator<TAggregateRoot, TIdentity>>();
            return services;
        }

        /// <summary>
        /// Configures core database services and behaviors based on the provided configuration.
        /// </summary>
        /// <typeparam name="TDatabaseConfiguration">The type of database configuration.</typeparam>
        /// <param name="services">The service collection to configure.</param>
        /// <param name="databaseConfiguration">The database configuration settings.</param>
        /// <returns>The service collection for chaining.</returns>
        /// <remarks>
        /// This method sets up:
        /// - Database configuration in the DI container
        /// - Unit of work pattern implementation
        /// - Transaction management (if enabled)
        /// - Core database services required by the application
        /// 
        /// The configuration type must inherit from DatabaseConfiguration to ensure
        /// proper setup of basic database behaviors.
        /// </remarks>
        public static IServiceCollection AddDatabase<TDatabaseConfiguration>(this IServiceCollection services, TDatabaseConfiguration databaseConfiguration)
            where TDatabaseConfiguration : DatabaseConfiguration
        {
            GuardClause.ArgumentIsNotNull(databaseConfiguration, nameof(databaseConfiguration));
            services.TryAddSingleton<DatabaseConfiguration>(databaseConfiguration);
            services.AddSingleton(new UnitOfWorkOptions
            {
                UseTransactions = databaseConfiguration.UseTransactions,
            });
            services.AddScoped<UnitOfWorkFactory>();
            if (databaseConfiguration.UseTransactions)
            {
                services.AddTransactionDecorator();
            }

            return services;
        }

        /// <summary>
        /// Registers the shared plumbing for one named data source. Called by provider packages from
        /// their <c>AddXxx(name, …)</c> builder extensions; not meant for application code.
        /// </summary>
        /// <param name="builder">The data-access builder.</param>
        /// <param name="descriptor">The source being added.</param>
        /// <param name="configuration">The source's configuration.</param>
        /// <returns>The same builder.</returns>
        /// <remarks>
        /// Adds the source to the registry (duplicate names throw); registers the first source's
        /// configuration as the un-keyed <see cref="DatabaseConfiguration"/> (back-compat);
        /// registers <see cref="CompositeUnitOfWork"/> as the single <see cref="IUnitOfWork"/>;
        /// adds the command transaction decorator when the source is transactional; and validates
        /// the registry on host start.
        /// </remarks>
        [EditorBrowsable(EditorBrowsableState.Never)]
        public static IDataAccessBuilder RegisterDataSourceCore(this IDataAccessBuilder builder, DataSourceDescriptor descriptor, DatabaseConfiguration configuration)
        {
            GuardClause.ArgumentIsNotNull(builder, nameof(builder));
            GuardClause.ArgumentIsNotNull(descriptor, nameof(descriptor));
            GuardClause.ArgumentIsNotNull(configuration, nameof(configuration));

            var services = builder.Services;
            var registry = builder.Registry;
            registry.AddSource(descriptor);

            services.TryAddSingleton<DatabaseConfiguration>(configuration);
            services.TryAddSingleton(new UnitOfWorkOptions { UseTransactions = descriptor.IsTransactional });
            services.TryAddScoped<UnitOfWorkFactory>();
            services.TryAddScoped<IUnitOfWork, CompositeUnitOfWork>();

            if (descriptor.IsTransactional)
                services.AddTransactionDecorator();

            if (registry.Sources.Count == 1)
            {
                services.AddOptions<DataAccessValidationOptions>()
                    .Validate(_ =>
                    {
                        registry.Validate();
                        return true;
                    })
                    .ValidateOnStart();
            }

            return builder;
        }

        /// <summary>
        /// Adds decortor to create transaction for command handlers.
        /// </summary>
        /// <param name="services">The service collection.</param>
        /// <returns>The service collection with the transaction pipeline behavior added.</returns>
        private static IServiceCollection AddTransactionDecorator(this IServiceCollection services)
        {
            services.TryAddScoped<ICommandTransactionManager, CommandTransactionManager>();
            if (services.All(x => x.IsKeyedService || x.ImplementationType != typeof(CommandTransactionDecorator<,>)))
                services.AddScoped(typeof(IPipelineBehavior<,>), typeof(CommandTransactionDecorator<,>));

            return services;
        }
    }

    /// <summary>
    /// Options marker whose validation runs <see cref="DataSourceRegistry.Validate"/> on host start.
    /// </summary>
    internal sealed class DataAccessValidationOptions
    {
    }
}
