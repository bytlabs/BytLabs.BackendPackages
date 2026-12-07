using BytLabs.DataAccess.MongoDB.Configuration;
using BytLabs.Multitenancy;
using GuardClauses;
using MongoDB.Driver;
using System.Collections.Concurrent;

namespace BytLabs.DataAccess.MongoDB
{
    /// <summary>
    /// Factory for creating MongoDB database instances with multi-tenancy support.
    /// Manages database connections and caches database instances.
    /// </summary>
    public class MongoDatabaseFactory
    {
        private readonly IMongoClient _mongoClient;
        private readonly MongoDatabaseConfiguration _databaseConfiguration;
        // Per factory (one factory per data source, each with its own client), so two sources on
        // different servers never share a cached database handle.
        private readonly ConcurrentDictionary<string, IMongoDatabase> Databases = new ConcurrentDictionary<string, IMongoDatabase>();

        /// <summary>
        /// Initializes a new instance of the MongoDatabaseFactory class
        /// </summary>
        /// <param name="mongoClient">The MongoDB client instance</param>
        /// <param name="databaseConfiguration">Configuration for the MongoDB database</param>
        public MongoDatabaseFactory(IMongoClient mongoClient, MongoDatabaseConfiguration databaseConfiguration)
        {
            GuardClause.ArgumentIsNotNull(mongoClient, nameof(mongoClient));
            GuardClause.ArgumentIsNotNull(databaseConfiguration, nameof(databaseConfiguration));

            _mongoClient = mongoClient;
            _databaseConfiguration = databaseConfiguration;
        }

        /// <summary>
        /// Gets or creates the MongoDB database of the specified tenant, named by this factory's own
        /// <see cref="MongoDatabaseConfiguration"/> (database name and naming convention).
        /// </summary>
        /// <param name="tenantId">The tenant identifier</param>
        /// <returns>A MongoDB database instance for the tenant</returns>
        public IMongoDatabase GetDatabaseForTenant(TenantId tenantId)
        {
            GuardClause.ArgumentIsNotNull(tenantId, nameof(tenantId));
            string multiTenantDatabaseName = MongoDatabaseHelper.GetDatabaseNameForTenant(_databaseConfiguration.DatabaseName, tenantId, _databaseConfiguration);

            return Databases.GetOrAdd(multiTenantDatabaseName, dbName => _mongoClient.GetDatabase(dbName));
        }

        /// <summary>
        /// Gets or creates a MongoDB database instance for the specified tenant.
        /// </summary>
        /// <param name="tenantId">The tenant identifier</param>
        /// <param name="databaseConfiguration">Ignored: the factory's own configuration decides the naming convention.</param>
        /// <returns>A MongoDB database instance for the tenant</returns>
        [Obsolete("The factory uses its own MongoDatabaseConfiguration; call GetDatabaseForTenant(TenantId).")]
        public IMongoDatabase GetDatabaseForTenant(TenantId tenantId, DatabaseConfiguration databaseConfiguration)
            => GetDatabaseForTenant(tenantId);
    }
}
