using BytLabs.DataAccess.UnitOfWork;

namespace BytLabs.DataAccess.Cassandra;

/// <summary>
/// The unit of work of a Cassandra source: never transactional, every operation is a no-op.
/// Cassandra writes are sent immediately and are not rolled back with the transactional source.
/// </summary>
public sealed class CassandraUnitOfWork(string name) : IDataSourceUnitOfWork
{
    /// <inheritdoc />
    public string DataSourceName { get; } = name;

    /// <summary>Always <c>false</c>.</summary>
    public bool IsTransactional => false;

    /// <inheritdoc />
    public Task OpenTransactionAsync() => Task.CompletedTask;

    /// <inheritdoc />
    public Task CommitAsync() => Task.CompletedTask;

    /// <inheritdoc />
    public Task RollbackAsync() => Task.CompletedTask;

    /// <inheritdoc />
    public void Dispose()
    {
    }
}
