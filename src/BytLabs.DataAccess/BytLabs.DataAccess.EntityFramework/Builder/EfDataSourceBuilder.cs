using BytLabs.DataAccess.Builder;
using BytLabs.Domain.Entities;
using Microsoft.EntityFrameworkCore;

namespace BytLabs.DataAccess.EntityFramework.Builder;

/// <summary>
/// Source builder returned by <c>AddEntityFramework&lt;TDbContext&gt;(name, …)</c>: binds aggregate
/// repositories to this Entity Framework data source.
/// </summary>
/// <typeparam name="TDbContext">The source's DbContext type.</typeparam>
public sealed class EfDataSourceBuilder<TDbContext> : DataSourceBuilder
    where TDbContext : DbContext
{
    internal EfDataSourceBuilder(IDataAccessBuilder root, string name) : base(root, name)
    {
    }

    /// <summary>
    /// Registers <c>IRepository&lt;TEntity,TIdentity&gt;</c> (write side, domain-event dispatching) and a
    /// no-tracking <c>IQueryable&lt;TEntity&gt;</c> (read side), both over this source's DbContext.
    /// </summary>
    /// <exception cref="BytLabs.Infrastructure.Exceptions.InfrastructureException">The entity is already bound to a data source.</exception>
    public EfDataSourceBuilder<TDbContext> WithRepository<TEntity, TIdentity>()
        where TEntity : class, IAggregateRoot<TIdentity>
    {
        EfRegistration.AddRepository<TEntity, TIdentity>(this, Name);
        return this;
    }
}
