using System.Collections.Concurrent;
using Cassandra;
using GuardClauses;

namespace BytLabs.DataAccess.Cassandra.Session;

/// <summary>
/// Prepares each distinct CQL text once per source. CQL texts carry the fully-qualified
/// <c>keyspace.table</c>, so the cache is effectively keyed by <c>(tenant keyspace, statement)</c>.
/// </summary>
public sealed class PreparedStatementCache
{
    private readonly CassandraSessionFactory _sessions;
    private readonly ConcurrentDictionary<string, Lazy<Task<PreparedStatement>>> _cache = new(StringComparer.Ordinal);

    /// <summary>Initializes the cache over a source's session.</summary>
    public PreparedStatementCache(CassandraSessionFactory sessions)
    {
        GuardClause.ArgumentIsNotNull(sessions, nameof(sessions));
        _sessions = sessions;
    }

    /// <summary>Returns the prepared statement for <paramref name="cql"/>, preparing it on first use.</summary>
    public async Task<PreparedStatement> GetAsync(string cql)
    {
        var entry = _cache.GetOrAdd(cql, text => new Lazy<Task<PreparedStatement>>(() => _sessions.GetSession().PrepareAsync(text)));
        try
        {
            return await entry.Value;
        }
        catch
        {
            // Do not cache failures (e.g. the table did not exist yet).
            _cache.TryRemove(new KeyValuePair<string, Lazy<Task<PreparedStatement>>>(cql, entry));
            throw;
        }
    }
}
