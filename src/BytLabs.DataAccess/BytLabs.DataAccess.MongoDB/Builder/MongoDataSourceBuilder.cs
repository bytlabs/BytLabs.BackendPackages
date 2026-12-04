using BytLabs.DataAccess.Builder;
using BytLabs.Domain.Entities;
using MongoDB.Bson.Serialization;

namespace BytLabs.DataAccess.MongoDB.Builder;

/// <summary>
/// Source builder returned by <c>AddMongo(name, …)</c>: binds aggregate repositories to this
/// MongoDB data source.
/// </summary>
public sealed class MongoDataSourceBuilder : DataSourceBuilder
{
    internal MongoDataSourceBuilder(IDataAccessBuilder root, string name) : base(root, name)
    {
    }

    /// <summary>
    /// Registers <c>IRepository&lt;TEntity,TIdentity&gt;</c> (domain-event dispatching),
    /// <c>IMongoCollection&lt;TEntity&gt;</c> and <c>IQueryable&lt;TEntity&gt;</c> over this source's database.
    /// </summary>
    /// <param name="collectionName">Collection name; defaults to the pluralised, kebab-cased type name.</param>
    /// <param name="autoMap">Whether to auto-map the BSON class map.</param>
    /// <param name="configureEntity">Extra BSON class-map configuration.</param>
    /// <exception cref="BytLabs.Infrastructure.Exceptions.InfrastructureException">The entity is already bound to a data source.</exception>
    public MongoDataSourceBuilder WithRepository<TEntity, TIdentity>(
        string? collectionName = null, bool autoMap = true, Action<BsonClassMap<TEntity>>? configureEntity = null)
        where TEntity : IAggregateRoot<TIdentity>
    {
        ServiceCollectionExtensions.AddRepository<TEntity, TIdentity>(this, Name, collectionName, autoMap, configureEntity);
        return this;
    }
}
