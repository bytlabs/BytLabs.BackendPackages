using System.Collections.Concurrent;
using BytLabs.Infrastructure.Exceptions;
using Cassandra;
using GuardClauses;

namespace BytLabs.DataAccess.Cassandra.Session;

/// <summary>
/// Prepares each distinct CQL text once per source. CQL texts carry the fully-qualified
/// <c>keyspace.table</c>, so the cache is effectively keyed by <c>(tenant keyspace, statement)</c>.
/// </summary>
internal sealed class PreparedStatementCache
{
    private readonly CassandraSessionFactory _sessions;
    private readonly ConcurrentDictionary<string, Lazy<Task<PreparedStatement>>> _cache = new(StringComparer.Ordinal);

    /// <summary>Initializes the cache over a source's session.</summary>
    public PreparedStatementCache(CassandraSessionFactory sessions)
    {
        GuardClause.ArgumentIsNotNull(sessions, nameof(sessions));
        _sessions = sessions;
    }

    /// <summary>
    /// Returns the prepared statement for <paramref name="cql"/>, preparing it on first use. Callers at the
    /// same time share one prepare; cancelling one of them ends only its own wait. A failure is not kept.
    /// </summary>
    /// <exception cref="DataSourceUnavailableException">Cassandra cannot be reached.</exception>
    /// <exception cref="TimeoutException">It took longer than <c>RequestTimeout</c>.</exception>
    public Task<PreparedStatement> GetAsync(string cql, CancellationToken ct) => GetAsync(cql, _sessions.StartRequest(), ct);

    /// <summary>As <see cref="GetAsync(string,CancellationToken)"/>, as one step of a call with a deadline.</summary>
    internal async Task<PreparedStatement> GetAsync(string cql, Deadline deadline, CancellationToken ct)
    {
        // First, so that a server that cannot be reached is reported as that and not as a slow prepare.
        var session = await _sessions.GetSessionAsync(deadline, ct);

        // Removed here and not by whoever saw it fail: every caller of then can have stopped waiting.
        if (_cache.TryGetValue(cql, out var failed) && failed.Value is { IsCompleted: true, IsCompletedSuccessfully: false })
            _cache.TryRemove(new KeyValuePair<string, Lazy<Task<PreparedStatement>>>(cql, failed));

        var entry = _cache.GetOrAdd(cql, text => new Lazy<Task<PreparedStatement>>(() => PrepareAsync(session, text)));
        try
        {
            return await entry.Value.WithinAsync(deadline.Left, ct);
        }
        // One with a cause is the prepare's own, and says why.
        catch (TimeoutException e) when (e.InnerException == null)
        {
            throw LimitedRequest.TimedOut(deadline, e);
        }
    }

    // Shared, so it has a limit of its own and no caller's token.
    private Task<PreparedStatement> PrepareAsync(ISession session, string cql)
        => LimitedRequest.RunAsync(_ => session.PrepareAsync(cql), idempotent: true, _sessions.StartRequest(), CancellationToken.None);
}
