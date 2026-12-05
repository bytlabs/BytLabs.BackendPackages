using BytLabs.Application.DataAccess;
using BytLabs.Application.UserContext;
using BytLabs.DataAccess.Builder;
using BytLabs.DataAccess.MongoDB.Builder;
using BytLabs.DataAccess.UnitOfWork;
using BytLabs.Infrastructure.Exceptions;
using BytLabs.DataAccess.MongoDB.Configuration;
using BytLabs.DataAccess.MongoDB.Conventions;
using BytLabs.DataAccess.MongoDB.DynamicData;
using BytLabs.DataAccess.MongoDB.DynamicData.Serializer;
using BytLabs.DataAccess.MongoDB.Extensions;
using BytLabs.DataAccess.MongoDB.Utils;
using BytLabs.Domain.Audit;
using BytLabs.Domain.DynamicData;
using BytLabs.Domain.Entities;
using BytLabs.Multitenancy;
using GuardClauses;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Logging;
using MongoDB.Bson;
using MongoDB.Bson.Serialization;
using MongoDB.Bson.Serialization.Serializers;
using MongoDB.Driver;
using System.Text.Json;

namespace BytLabs.DataAccess.MongoDB
{
    /// <summary>
    /// Dependency-injection extensions for the MongoDB data-access package.
    /// </summary>
    public static class ServiceCollectionExtensions
    {
        /// <summary>
        /// The source name the legacy <see cref="AddMongoDatabase"/> registers under.
        /// </summary>
        public const string DefaultSourceName = "MongoDefault";

        /// <summary>
        /// Registers a single MongoDB data source (database-per-tenant, BSON conventions, unit of work,
        /// command transactions when <c>UseTransactions</c> is true).
        /// </summary>
        /// <remarks>
        /// Equivalent to <c>services.AddDataAccess().AddMongo("MongoDefault", config)</c>. To register several
        /// data sources, use <c>AddDataAccess()</c> directly.
        /// </remarks>
        public static IServiceCollection AddMongoDatabase(this IServiceCollection service,
            MongoDatabaseConfiguration config)
        {
            GuardClause.ArgumentIsNotNull(config, nameof(config));

            AddMongoSource(service.AddDataAccess(), DefaultSourceName, config, legacy: true);
            return service;
        }

        /// <summary>
        /// Adds a named MongoDB data source whose configuration binds from
        /// <paramref name="configSection"/>, or <c>DataSources:{name}</c> when that is <c>null</c>.
        /// </summary>
        /// <param name="builder">The data-access builder (from <c>AddDataAccess(configuration)</c>).</param>
        /// <param name="name">The source name; also the key of its keyed services.</param>
        /// <param name="configSection">Section to bind instead of <c>DataSources:{name}</c>, e.g. the legacy <c>MongoDatabaseConfiguration</c>.</param>
        /// <exception cref="InfrastructureException">The section is missing.</exception>
        public static MongoDataSourceBuilder AddMongo(this IDataAccessBuilder builder, string name, string? configSection = null)
        {
            GuardClause.ArgumentIsNotNull(builder, nameof(builder));
            GuardClause.ArgumentIsNotNull(name, nameof(name));

            var section = DataSourceBuilder.SectionFor(builder.Configuration, name, configSection)
                ?? throw new InfrastructureException(
                    $"Configuration section '{DataSourceBuilder.DefaultSectionPath(name, configSection)}' for MongoDB data source '{name}' was not found.");

            var config = section.Get<MongoDatabaseConfiguration>() ?? new MongoDatabaseConfiguration();
            return builder.AddMongo(name, config);
        }

        /// <summary>
        /// Adds a named MongoDB data source with an explicit configuration object.
        /// </summary>
        /// <remarks>
        /// Registers, keyed by <paramref name="name"/>: the configuration, <see cref="IMongoClient"/>,
        /// <see cref="MongoDatabaseFactory"/>, the scoped per-tenant <see cref="IMongoDatabase"/> and the
        /// source's unit of work. While this is the only MongoDB source, un-keyed aliases of those are
        /// registered too; adding a second MongoDB source removes them. The source is transactional
        /// exactly when <c>UseTransactions</c> is true; without transactions its writes go out
        /// immediately and are never rolled back.
        /// </remarks>
        public static MongoDataSourceBuilder AddMongo(this IDataAccessBuilder builder, string name, MongoDatabaseConfiguration config)
            => AddMongoSource(builder, name, config, legacy: false);

        private static MongoDataSourceBuilder AddMongoSource(IDataAccessBuilder builder, string name, MongoDatabaseConfiguration config, bool legacy)
        {
            GuardClause.ArgumentIsNotNull(builder, nameof(builder));
            GuardClause.ArgumentIsNotNull(name, nameof(name));
            GuardClause.ArgumentIsNotNull(config, nameof(config));

            if (config.IgnoreDatabaseNamingConvention == false)
            {
                MongoDbConventions.RegisterMongoConventions();
            }

            RegisterBaseEntityMongoClassMap();

            RegisterDynamicDataClassMaps();

            RegisterDynamicDataSerializer();

            builder.RegisterDataSourceCore(new DataSourceDescriptor(name, MongoProvider, config.UseTransactions, legacy), config);

            RegisterMongoDbServices(builder, name, config, legacy);

            return new MongoDataSourceBuilder(builder, name);
        }

        internal const string MongoProvider = "MongoDB";

        private static void RegisterDynamicDataSerializer()
        {
            BsonSerializer.TryRegisterSerializer(typeof(JsonElement), new JsonElementSerializer());
        }

        /// <summary>
        /// Registers <c>IRepository&lt;TEntity,TIdentity&gt;</c>, <c>IMongoCollection&lt;TEntity&gt;</c> and
        /// <c>IQueryable&lt;TEntity&gt;</c> for an aggregate on the single registered MongoDB data source.
        /// </summary>
        /// <remarks>
        /// With several MongoDB sources, use <c>AddDataAccess().AddMongo(name, …).WithRepository&lt;…&gt;()</c>.
        /// </remarks>
        /// <exception cref="InfrastructureException">Several MongoDB data sources are registered.</exception>
        public static IServiceCollection AddMongoRepository<TEntity, TIdentity>(this IServiceCollection services,
            string? collectionName = null, bool autoMap = true, Action<BsonClassMap<TEntity>>? configureEntity = null)
            where TEntity : IAggregateRoot<TIdentity>
        {
            var builder = services.AddDataAccess();
            var sources = builder.Registry.SourcesOf(MongoProvider);
            if (sources.Count > 1)
                throw new InfrastructureException(
                    $"Several MongoDB data sources are registered; bind '{typeof(TEntity).Name}' with " +
                    "AddDataAccess().AddMongo(name, …).WithRepository<…>().");

            var sourceName = sources.Count == 1 ? sources[0].Name : null;
            if (sourceName != null && builder.Registry.FindSourceFor(typeof(TEntity)) == sourceName)
                return services; // already registered; a repeat call was a no-op before data sources existed

            AddRepository<TEntity, TIdentity>(builder, sourceName, collectionName, autoMap, configureEntity);
            return services;
        }

        internal static void AddRepository<TEntity, TIdentity>(IDataAccessBuilder builder, string? sourceName,
            string? collectionName, bool autoMap, Action<BsonClassMap<TEntity>>? configureEntity)
            where TEntity : IAggregateRoot<TIdentity>
        {
            var services = builder.Services;

            // A null source name means "no Mongo source registered yet" (legacy AddMongoRepository called
            // before AddMongoDatabase): resolve the un-keyed services as before.
            IMongoDatabase Database(IServiceProvider sp) => sourceName == null
                ? sp.GetRequiredService<IMongoDatabase>()
                : sp.GetRequiredKeyedService<IMongoDatabase>(sourceName);

            MongoUnitOfWork UnitOfWork(IServiceProvider sp) => sourceName == null
                ? sp.GetRequiredService<MongoUnitOfWork>()
                : (MongoUnitOfWork)sp.GetRequiredKeyedService<IDataSourceUnitOfWork>(sourceName);

            if (sourceName != null)
                builder.Registry.BindEntity(typeof(TEntity), sourceName);

            RegisterMongoClassMapForEntities<TEntity, TIdentity>(autoMap, configureEntity);

            //convert collection name into MongoRepositoryOption to find name by generic entity type
            var dbCollectionName = collectionName ?? MongoDatabaseHelper.CreateCollectionName<TEntity>();
            services.TryAddSingleton(new MongoRepositoryOptions<TEntity>() { CollectionName = dbCollectionName });

            //DI generic mongo collection
            services.TryAddScoped(sp =>
            {
                var mongoRepositoryOptions = sp.GetRequiredService<MongoRepositoryOptions<TEntity>>();
                return Database(sp).GetCollection<TEntity>(mongoRepositoryOptions.CollectionName);
            });

            //DI generic IQuerable<TEntity>
            services.TryAddScoped(sp =>
            {
                var mongoRepositoryOptions = sp.GetRequiredService<MongoRepositoryOptions<TEntity>>();
                return Database(sp).GetCollection<TEntity>(mongoRepositoryOptions.CollectionName).AsQueryable();
            });

            //Add generic mongo repository implementation
            services.TryAddScoped<IRepository<TEntity, TIdentity>>(sp => new MongoRepository<TEntity, TIdentity>(
                sp.GetRequiredService<IMongoCollection<TEntity>>(),
                sp.GetRequiredService<IUserContextProvider>(),
                UnitOfWork(sp)));

            //Adds domain event dispatcher decorator around the generic mongo repository implementation
            services.AddDomainEventsDecorator<TEntity, TIdentity>();
        }

        internal static void RegisterMongoClassMapForEntities<TEntity, TIdentity>(bool autoMap, Action<BsonClassMap<TEntity>>? configureEntity) where TEntity : IAggregateRoot<TIdentity>
        {

            if (AggregateRootUtils.IsInheritingFromAggregateRootBase<TEntity, TIdentity>())
            {
                BsonClassMap.TryRegisterClassMap<AggregateRootBase<TIdentity>>(cm =>
                {
                    cm.AutoMap();
                    cm.UnmapProperty(it => it.DomainEvents);
                });
            }

            BsonClassMap.TryRegisterClassMap<TEntity>(cm =>
            {
                if (autoMap)
                {
                    cm.AutoMap();
                }

                if (AggregateRootUtils.IsImplementingIAggregateRoot<TEntity, TIdentity>())
                {
                    cm.UnmapProperty(it => it.DomainEvents);
                }

                configureEntity?.Invoke(cm);
            });
        }

        private static void RegisterBaseEntityMongoClassMap()
        {
            BsonClassMap.TryRegisterClassMap<Entity<string>>(cm =>
            {
                cm.AutoMap();
                cm.MapIdMember(c => c.Id)
                    .SetSerializer(new StringSerializer(BsonType.String));

            });

            var guidSerializer = new GuidSerializer(GuidRepresentation.Standard);
            BsonSerializer.TryRegisterSerializer(guidSerializer);
            BsonClassMap.TryRegisterClassMap<Entity<Guid>>(cm =>
            {
                cm.AutoMap();
                cm.MapIdMember(c => c.Id)
                    .SetSerializer(guidSerializer);
            });
        }

        private static void RegisterDynamicDataClassMaps()
        {
            BsonClassMap.TryRegisterClassMap<FormDataSchema>(cm =>
            {
                cm.AutoMap();
                cm.MapMember(c => c.Key).SetDefaultValue(() => string.Empty);
                cm.MapMember(c => c.SampleData).SetDefaultValue(() => new DataSchema(string.Empty, string.Empty));
                cm.MapMember(c => c.FormSchema).SetDefaultValue(() => new DataSchema(string.Empty, string.Empty));
                cm.MapMember(c => c.FormUi).SetDefaultValue(() => new DataSchema(string.Empty, string.Empty));
                cm.MapCreator(value => new FormDataSchema(value.Key, value.SampleData, value.FormSchema, value.FormUi));
            });

            BsonClassMap.TryRegisterClassMap<TableDataSchema>(cm =>
            {
                cm.AutoMap();
                cm.MapMember(c => c.Columns).SetDefaultValue(() => new DataSchema(string.Empty, string.Empty));
                cm.MapMember(c => c.Filter).SetDefaultValue(() => new DataSchema(string.Empty, string.Empty));
                cm.MapMember(c => c.SampleData).SetDefaultValue(() => new DataSchema(string.Empty, string.Empty));
                cm.MapMember(c => c.Details).SetDefaultValue(() => new DataSchema(string.Empty, string.Empty));
                cm.MapCreator(value => new TableDataSchema(value.SampleData, value.Columns, value.Filter, value.Details));
            });

            BsonClassMap.TryRegisterClassMap<DataSchema>(cm =>
            {
                cm.AutoMap();
                cm.MapMember(c => c.Type).SetDefaultValue(() => string.Empty);
                cm.MapMember(c => c.Data).SetDefaultValue(() => string.Empty);
                cm.MapCreator(value => new DataSchema(value.Type, value.Data));
            });
        }

        private static void RegisterMongoDbServices(IDataAccessBuilder builder, string name, MongoDatabaseConfiguration config, bool legacy)
        {
            var service = builder.Services;

            service.AddKeyedSingleton(name, config);

            service.AddKeyedSingleton<IMongoClient>(name, (s, _) =>
            {
                var settings = MongoClientSettings.FromConnectionString(config.ConnectionString);
                var loggerFactory = s.GetService<ILoggerFactory>();
                if (loggerFactory != null)
                    settings.LoggingSettings = new(loggerFactory);
                return new MongoClient(settings);
            });

            //Single factory per source that keeps the database handles of its tenants
            service.AddKeyedSingleton(name, (s, key) =>
                new MongoDatabaseFactory(s.GetRequiredKeyedService<IMongoClient>(key), config));

            //DI database based on tenant
            service.AddKeyedScoped<IMongoDatabase>(name, (provider, key) =>
                provider.GetRequiredKeyedService<MongoDatabaseFactory>(key)
                    .GetDatabaseForTenant(provider.GetRequiredService<ITenantIdProvider>().GetTenantId()));

            //DI mongo unitOfWork implementation
            service.AddKeyedScoped<IDataSourceUnitOfWork>(name, (sp, key) =>
                new MongoUnitOfWork(sp.GetRequiredKeyedService<IMongoDatabase>(key), name, config.UseTransactions));
            service.AddScoped<IDataSourceUnitOfWork>(sp => sp.GetRequiredKeyedService<IDataSourceUnitOfWork>(name));

            // Un-keyed aliases, kept only while this is the only Mongo source.
            builder.ApplySoleSourceAliases(MongoProvider,
                ServiceDescriptor.Singleton(config),
                ServiceDescriptor.Singleton(sp => sp.GetRequiredKeyedService<IMongoClient>(name)),
                ServiceDescriptor.Singleton(sp => sp.GetRequiredKeyedService<MongoDatabaseFactory>(name)),
                ServiceDescriptor.Scoped(sp => sp.GetRequiredKeyedService<IMongoDatabase>(name)),
                ServiceDescriptor.Scoped(sp => (MongoUnitOfWork)sp.GetRequiredKeyedService<IDataSourceUnitOfWork>(name)));

            // AddMongoDatabase never registered a health check; adding one now could turn an
            // existing /health endpoint unhealthy on upgrade, so only named sources get it.
            if (legacy)
            {
                service.AddHealthChecks(); // what AddMongoDatabase always did: the service, no checks
                return;
            }

            service.AddHealthChecks().Add(new HealthCheckRegistration(
                $"mongo:{name}",
                sp => new MongoDataSourceHealthCheck(sp.GetRequiredKeyedService<IMongoClient>(name)),
                failureStatus: null,
                tags: MongoHealthChecks.DataSourceTags));
        }
    }
}
