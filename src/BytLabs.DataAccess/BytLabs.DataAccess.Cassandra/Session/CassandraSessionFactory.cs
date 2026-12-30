using System.Net.Security;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using BytLabs.DataAccess.Cassandra.Configuration;
using BytLabs.Infrastructure.Exceptions;
using Cassandra;
using GuardClauses;

namespace BytLabs.DataAccess.Cassandra.Session;

/// <summary>
/// Owns the one driver <see cref="Cluster"/> / <see cref="ISession"/> of a Cassandra data source
/// (the driver recommends one per application). The session has no default keyspace: statements
/// use fully-qualified <c>keyspace.table</c> names, so one session serves every tenant.
/// </summary>
/// <remarks>
/// Nothing here holds a thread while Cassandra is slow or away: callers share one connect in the
/// background, and wait for it and for their request at most <c>RequestTimeout</c>. Schema work waits up to
/// <c>Schema.ConnectionWait</c> for the connect. Once connected, the driver replaces lost connections by itself,
/// at most <c>ReconnectDelay</c> apart.
/// </remarks>
public sealed class CassandraSessionFactory : IDisposable
{
    private readonly CassandraDatabaseConfiguration _config;
    private readonly object _gate = new();
    private Cluster? _cluster;
    private Task<ISession>? _connect;
    private Deadline _nextConnect;
    private bool _disposed;

    /// <summary>
    /// Initializes the factory. Nothing connects until <see cref="GetSessionAsync(CancellationToken)"/> or
    /// <see cref="ExecuteAsync(IStatement,CancellationToken)"/> is first called, or the host starts.
    /// </summary>
    /// <exception cref="NotSupportedException"><c>Auth.Mode</c> is <c>AwsSigV4</c>.</exception>
    /// <exception cref="InfrastructureException">The configuration cannot work (no contact points, bad consistency name, a time limit that is not positive, <c>MaxRowsPerDelete</c> below 1).</exception>
    public CassandraSessionFactory(CassandraDatabaseConfiguration config)
    {
        GuardClause.ArgumentIsNotNull(config, nameof(config));

        if (config.Auth.Mode == CassandraAuthMode.AwsSigV4)
            throw new NotSupportedException(
                "AwsSigV4 auth is not available for the C# driver; use Keyspaces service-specific credentials with Auth.Mode=UsernamePassword.");

        if (config.ContactPoints.Count == 0)
            throw new InfrastructureException("A Cassandra data source needs at least one entry in ContactPoints.");

        EnsureTimeLimit(config.ConnectTimeout, nameof(config.ConnectTimeout));
        EnsureTimeLimit(config.RequestTimeout, nameof(config.RequestTimeout));
        EnsureTimeLimit(config.ReconnectDelay, nameof(config.ReconnectDelay));
        EnsureTimeLimit(config.Schema.ConnectionWait, $"{nameof(config.Schema)}.{nameof(config.Schema.ConnectionWait)}");
        EnsureTimeLimit(config.Schema.ActivePollTimeout, $"{nameof(config.Schema)}.{nameof(config.Schema.ActivePollTimeout)}");

        if (config.MaxRowsPerDelete < 1)
            throw new InfrastructureException(
                $"{nameof(config.MaxRowsPerDelete)} of a Cassandra data source must be at least 1, but is {config.MaxRowsPerDelete}.");

        Consistency = ParseConsistency(config.Consistency);
        _config = config;
    }

    /// <summary>The consistency level every statement of this source uses.</summary>
    public ConsistencyLevel Consistency { get; }

    /// <summary>
    /// Returns the source's session, connecting when nothing has yet. Callers at the same time share one connect, which
    /// goes on when a caller stops waiting. After a failed connect, calls fail at once for <c>ReconnectDelay</c>;
    /// the next one then starts a new connect.
    /// </summary>
    /// <param name="ct">Ends this caller's wait only.</param>
    /// <exception cref="DataSourceUnavailableException">Cassandra cannot be reached, or not within <c>RequestTimeout</c>.</exception>
    /// <exception cref="ObjectDisposedException">The factory is disposed.</exception>
    public Task<ISession> GetSessionAsync(CancellationToken ct) => GetSessionAsync(StartRequest(), ct);

    /// <summary>
    /// Runs a statement, connecting first when needed. Connecting, the request and any new tries together take at
    /// most <c>RequestTimeout</c>. A statement marked idempotent is tried again while the server is busy.
    /// </summary>
    /// <exception cref="DataSourceUnavailableException">Cassandra cannot be reached.</exception>
    /// <exception cref="TimeoutException">The request took longer than <c>RequestTimeout</c>. When the server was
    /// too busy to take it, its own error is the inner exception.</exception>
    public async Task<RowSet> ExecuteAsync(IStatement statement, CancellationToken ct)
    {
        GuardClause.ArgumentIsNotNull(statement, nameof(statement));

        var deadline = StartRequest();
        return await ExecuteAsync(await GetSessionAsync(deadline, ct), statement, deadline, ct);
    }

    /// <summary>The deadline of a call that starts now.</summary>
    internal Deadline StartRequest() => Deadline.After(_config.RequestTimeout);

    /// <summary>
    /// As <see cref="GetSessionAsync(CancellationToken)"/>, for schema work: waits up to <c>Schema.ConnectionWait</c>,
    /// not <c>RequestTimeout</c>. A connect that fails, or failed just before, surfaces at once.
    /// </summary>
    internal Task<ISession> GetSessionForSchemaAsync(CancellationToken ct)
        => GetSessionAsync(Deadline.After(_config.Schema.ConnectionWait), ct);

    /// <summary>As <see cref="GetSessionAsync(CancellationToken)"/>, as one step of a call with a deadline.</summary>
    internal async Task<ISession> GetSessionAsync(Deadline deadline, CancellationToken ct)
    {
        try
        {
            return await SharedConnect().WithinAsync(deadline.Left, ct);
        }
        catch (TimeoutException e)
        {
            throw new DataSourceUnavailableException(LimitedRequest.Unreachable, e);
        }
    }

    /// <summary>As <see cref="ExecuteAsync(IStatement,CancellationToken)"/>, as one step of a call with a deadline.</summary>
    internal static async Task<RowSet> ExecuteAsync(ISession session, IStatement statement, Deadline deadline, CancellationToken ct)
    {
        var own = statement.ReadTimeoutMillis;
        try
        {
            return await LimitedRequest.RunAsync(left =>
            {
                // The driver gives the request up when the caller does. Not if it moves to the next server (see
                // NextServerRetryPolicy): the timeout starts anew there, so that work can outlive the deadline.
                // The caller is not held by it.
                var millis = Millis(left);
                statement.SetReadTimeoutMillis(own > 0 ? Math.Min(own, millis) : millis);
                return session.ExecuteAsync(statement);
            }, statement.IsIdempotent == true, deadline, ct);
        }
        finally
        {
            statement.SetReadTimeoutMillis(own);
        }
    }

    /// <summary>Shuts the cluster down. A connect that is still running shuts its own down when it ends.</summary>
    public void Dispose()
    {
        Cluster? cluster;
        lock (_gate)
        {
            _disposed = true;
            cluster = _cluster;
            _cluster = null;
        }

        // Also disposes its session.
        cluster?.Dispose();
    }

    /// <summary>The connect every caller shares, started when there is none; it has no time limit of its own.</summary>
    internal Task<ISession> SharedConnect()
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_connect == null || (_connect.IsFaulted && _nextConnect.Left == TimeSpan.Zero))
                // On the pool: building a cluster reads the certificate file, among other things.
                _connect = Task.Run(ConnectAsync);
            return _connect;
        }
    }

    private async Task<ISession> ConnectAsync()
    {
        Cluster? cluster = null;
        try
        {
            cluster = BuildCluster();
            var session = await cluster.ConnectAsync();
            lock (_gate)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                _cluster = cluster;
            }

            return session;
        }
        catch (Exception e)
        {
            await ShutDownAsync(cluster);
            lock (_gate)
                _nextConnect = Deadline.After(_config.ReconnectDelay);
            if (e is ObjectDisposedException && _disposed)
                throw;
            throw new DataSourceUnavailableException(LimitedRequest.Unreachable, e);
        }
    }

    private static async Task ShutDownAsync(Cluster? cluster)
    {
        try
        {
            if (cluster != null)
                await cluster.ShutdownAsync();
        }
        catch (Exception)
        {
            // Why the connect failed is what the caller needs to see.
        }
    }

    private Cluster BuildCluster()
    {
        var builder = Cluster.Builder()
            .AddContactPoints(_config.ContactPoints.ToArray())
            .WithPort(_config.Port)
            .WithLoadBalancingPolicy(new TokenAwarePolicy(new DCAwareRoundRobinPolicy(_config.LocalDatacenter)))
            .WithQueryOptions(new QueryOptions()
                .SetConsistencyLevel(Consistency)
                // Else a prepare waits for every connected server, and one that is stuck makes all of them fail.
                // The driver prepares on a server that does not know the statement when it first gets there.
                .SetPrepareOnAllHosts(false))
            // Host names are looked up while connecting, not in Build(), which would hold a thread for it.
            .WithUnresolvedContactPoints(true)
            .WithSocketOptions(new SocketOptions()
                .SetConnectTimeoutMillis(Millis(_config.ConnectTimeout))
                .SetReadTimeoutMillis(Millis(_config.RequestTimeout))
                // A connection that went silent is replaced after this many unanswered requests (the driver's own
                // number is 64: minutes of failed calls on a source with little traffic).
                .SetDefunctReadTimeoutThreshold(10))
            .WithRetryPolicy(new NextServerRetryPolicy())
            .WithReconnectionPolicy(new ExponentialReconnectionPolicy(
                Math.Min(1000, Millis(_config.ReconnectDelay)), Millis(_config.ReconnectDelay)));

        if (_config.Tls.Enabled)
            builder = builder.WithSSL(BuildSslOptions(_config.Tls));

        if (_config.Auth.Mode == CassandraAuthMode.UsernamePassword)
            builder = builder.WithAuthProvider(new PlainTextAuthProvider(_config.Auth.Username ?? string.Empty, _config.Auth.Password ?? string.Empty));

        return builder.Build();
    }

    private static SSLOptions BuildSslOptions(CassandraTlsConfiguration tls)
    {
        if (tls.CaCertificatePath == null)
            return new SSLOptions(SslProtocols.Tls12 | SslProtocols.Tls13, true, (_, _, _, errors) => errors == SslPolicyErrors.None);

        var ca = new X509Certificate2(tls.CaCertificatePath);
        return new SSLOptions(SslProtocols.Tls12 | SslProtocols.Tls13, true, (_, certificate, sent, errors) => IsTrusted(ca, certificate, sent, errors));
    }

    /// <summary>Whether the server's certificate has the right name and chains to <paramref name="ca"/>.</summary>
    /// <param name="ca">The one root that is trusted.</param>
    /// <param name="certificate">The server's certificate.</param>
    /// <param name="sent">The chain .NET tried to build; its extra store holds the certificates the server sent.</param>
    /// <param name="errors">What .NET found wrong, judged by the operating system's trust store.</param>
    internal static bool IsTrusted(X509Certificate2 ca, X509Certificate? certificate, X509Chain? sent, SslPolicyErrors errors)
    {
        if (errors == SslPolicyErrors.None)
            return true;
        if (certificate == null || (errors & ~SslPolicyErrors.RemoteCertificateChainErrors) != 0)
            return false;

        using var chain = new X509Chain();
        chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
        chain.ChainPolicy.CustomTrustStore.Add(ca);
        // To build the chain with, not to trust: a server certificate is often signed by an intermediate.
        if (sent != null)
            chain.ChainPolicy.ExtraStore.AddRange(sent.ChainPolicy.ExtraStore);
        chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
        return chain.Build(new X509Certificate2(certificate));
    }

    // Whole milliseconds, rounded up: the driver reads 0 as "no limit".
    private static int Millis(TimeSpan time) => (int)Math.Max(1, Math.Ceiling(time.TotalMilliseconds));

    private static void EnsureTimeLimit(TimeSpan value, string setting)
    {
        // The driver counts milliseconds in an int.
        if (value <= TimeSpan.Zero || value.TotalMilliseconds > int.MaxValue)
            throw new InfrastructureException($"{setting} of a Cassandra data source must be more than zero and at most 24 days, but is {value}.");
    }

    private static ConsistencyLevel ParseConsistency(string value)
        => Enum.TryParse<ConsistencyLevel>(value, ignoreCase: true, out var level)
            ? level
            : throw new InfrastructureException($"'{value}' is not a Cassandra consistency level (e.g. LocalQuorum, LocalOne, Quorum).");
}
