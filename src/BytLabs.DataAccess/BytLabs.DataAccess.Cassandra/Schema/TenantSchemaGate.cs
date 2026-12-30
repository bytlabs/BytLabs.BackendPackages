using System.Collections.Concurrent;
using BytLabs.DataAccess.Cassandra.Session;
using GuardClauses;

namespace BytLabs.DataAccess.Cassandra.Schema;

/// <summary>
/// Makes a tenant's keyspace and tables the first time the tenant is used
/// (<c>Schema.CreateOnFirstUse</c>; development and tests). One per data source.
/// </summary>
/// <remarks>
/// <para>
/// Never use it in production: any tenant key that reaches a request would make a keyspace.
/// </para>
/// <para>
/// A tenant's schema is made once in the life of the gate. <c>ClearTenantAsync</c> and dropping a keyspace by hand
/// do not reset it: after a <c>DROP KEYSPACE</c>, the tenant's calls fail until the process starts again or
/// <see cref="ICassandraSchemaManager.EnsureTenantSchemaAsync"/> is called.
/// </para>
/// </remarks>
internal sealed class TenantSchemaGate
{
    private readonly ICassandraSchemaManager _schema;
    private readonly ConcurrentDictionary<string, Lazy<Task>> _tenants = new(StringComparer.Ordinal);

    /// <summary>Initializes the gate.</summary>
    public TenantSchemaGate(ICassandraSchemaManager schema)
    {
        GuardClause.ArgumentIsNotNull(schema, nameof(schema));
        _schema = schema;
    }

    /// <summary>
    /// Waits until the tenant's schema is there. Calls at once share one creation; one that failed is tried
    /// again by the next call. The schema manager's time limits hold, and no other.
    /// </summary>
    /// <param name="tenantId">The tenant.</param>
    /// <param name="ct">Ends this call's wait only: the creation goes on for the others.</param>
    /// <exception cref="BytLabs.Infrastructure.Exceptions.InfrastructureException">
    /// As for <see cref="ICassandraSchemaManager.EnsureTenantSchemaAsync"/>; a tenant that may not use the source
    /// throws before anything is made.
    /// </exception>
    public Task EnsureAsync(string tenantId, CancellationToken ct)
    {
        GuardClause.ArgumentIsNotNull(tenantId, nameof(tenantId));
        return _tenants.GetOrAdd(tenantId, id => new Lazy<Task>(() => CreateAsync(id).ObserveError())).Value.WaitAsync(ct);
    }

    private async Task CreateAsync(string tenantId)
    {
        try
        {
            // No caller's token: the creation is shared.
            await _schema.EnsureTenantSchemaAsync(tenantId, CancellationToken.None);
        }
        catch
        {
            _tenants.TryRemove(tenantId, out _);
            throw;
        }
    }
}
