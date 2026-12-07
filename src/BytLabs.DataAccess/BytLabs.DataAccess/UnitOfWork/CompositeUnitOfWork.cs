using BytLabs.Application.DataAccess;
using BytLabs.DataAccess.Builder;
using GuardClauses;

namespace BytLabs.DataAccess.UnitOfWork;

/// <summary>
/// The service's single <see cref="IUnitOfWork"/>: drives the unit of work of every registered
/// data source.
/// </summary>
/// <remarks>
/// <list type="bullet">
/// <item><description>Only transactional sources are opened, committed and rolled back.
/// Non-transactional sources (Cassandra, MongoDB without transactions) write immediately.</description></item>
/// <item><description>By default exactly one source is transactional. With
/// <see cref="IDataAccessBuilder.AllowNonAtomicMultiSourceCommit"/> several are, and they commit in
/// registration order, best-effort: a failing later commit does not undo an earlier one.</description></item>
/// <item><description><b>There is no cross-store atomicity.</b> Rolling back the transactional source does
/// not undo writes already sent to a non-transactional one.</description></item>
/// </list>
/// </remarks>
public sealed class CompositeUnitOfWork : IUnitOfWork
{
    private readonly IReadOnlyList<IDataSourceUnitOfWork> _parts;
    private readonly IReadOnlyList<IDataSourceUnitOfWork> _transactional;

    /// <summary>
    /// Initializes the composite and validates the registration.
    /// </summary>
    /// <param name="parts">The unit of work of every data source.</param>
    /// <param name="registry">The data-source registry; validated here.</param>
    /// <exception cref="BytLabs.Infrastructure.Exceptions.InfrastructureException">The registry is invalid.</exception>
    public CompositeUnitOfWork(IEnumerable<IDataSourceUnitOfWork> parts, DataSourceRegistry registry)
    {
        GuardClause.ArgumentIsNotNull(parts, nameof(parts));
        GuardClause.ArgumentIsNotNull(registry, nameof(registry));

        registry.Validate();

        int Order(IDataSourceUnitOfWork part)
        {
            for (var i = 0; i < registry.Sources.Count; i++)
                if (string.Equals(registry.Sources[i].Name, part.DataSourceName, StringComparison.OrdinalIgnoreCase))
                    return i;
            return int.MaxValue;
        }

        _parts = parts.Select((p, i) => (p, i)).OrderBy(x => Order(x.p)).ThenBy(x => x.i).Select(x => x.p).ToList();
        _transactional = _parts.Where(p => p.IsTransactional).ToList();
    }

    // Parts with an open transaction that has not been committed yet. A rollback only touches
    // these: a part that already committed, or never opened, has nothing to roll back, and asking
    // it to would throw and hide the error that caused the rollback.
    private readonly List<IDataSourceUnitOfWork> _pending = new();

    /// <summary>
    /// Opens a transaction on every transactional source. If one fails to open, the ones already
    /// opened are rolled back and the original failure is rethrown.
    /// </summary>
    public async Task OpenTransactionAsync()
    {
        foreach (var part in _transactional)
        {
            try
            {
                await part.OpenTransactionAsync();
            }
            catch
            {
                await RollbackPendingQuietlyAsync();
                throw;
            }

            _pending.Add(part);
        }
    }

    /// <summary>Commits every transactional source, in registration order.</summary>
    public async Task CommitAsync()
    {
        foreach (var part in _transactional)
        {
            await part.CommitAsync();
            _pending.Remove(part);
        }
    }

    /// <summary>
    /// Rolls back every transactional source. All are attempted even when one fails; the first
    /// failure is then rethrown. Writes already sent to non-transactional sources remain.
    /// </summary>
    public async Task RollbackAsync()
    {
        Exception? first = null;
        foreach (var part in _pending.ToList())
        {
            try
            {
                await part.RollbackAsync();
            }
            catch (Exception ex)
            {
                first ??= ex;
            }

            _pending.Remove(part);
        }

        if (first != null)
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(first).Throw();
    }

    private async Task RollbackPendingQuietlyAsync()
    {
        try
        {
            await RollbackAsync();
        }
        catch
        {
            // The open failure is the error worth reporting; a failed clean-up must not replace it.
        }
    }

    /// <summary>Disposes every part.</summary>
    public void Dispose()
    {
        foreach (var part in _parts)
            part.Dispose();
    }
}
