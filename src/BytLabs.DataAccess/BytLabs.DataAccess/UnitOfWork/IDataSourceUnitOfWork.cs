using BytLabs.Application.DataAccess;

namespace BytLabs.DataAccess.UnitOfWork;

/// <summary>
/// The unit of work of one named data source. <see cref="CompositeUnitOfWork"/> drives all of them
/// as the service's single <see cref="IUnitOfWork"/>.
/// </summary>
public interface IDataSourceUnitOfWork : IUnitOfWork
{
    /// <summary>Gets the name of the data source this unit of work belongs to.</summary>
    string DataSourceName { get; }

    /// <summary>
    /// Gets whether the source takes part in the command transaction. Non-transactional sources
    /// write immediately and are never opened, committed or rolled back by the composite.
    /// </summary>
    bool IsTransactional { get; }
}
