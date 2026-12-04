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
public sealed class CassandraSessionFactory : IDisposable
{
    private readonly CassandraDatabaseConfiguration _config;
    private readonly object _gate = new();
    private Cluster? _cluster;
    private ISession? _session;

    /// <summary>
    /// Initializes the factory. Nothing connects until <see cref="GetSession"/> is first called.
    /// </summary>
    /// <exception cref="NotSupportedException"><c>Auth.Mode</c> is <c>AwsSigV4</c>.</exception>
    /// <exception cref="InfrastructureException">The configuration cannot work (no contact points, bad consistency name).</exception>
    public CassandraSessionFactory(CassandraDatabaseConfiguration config)
    {
        GuardClause.ArgumentIsNotNull(config, nameof(config));

        if (config.Auth.Mode == CassandraAuthMode.AwsSigV4)
            throw new NotSupportedException(
                "AwsSigV4 auth is not available for the C# driver; use Keyspaces service-specific credentials with Auth.Mode=UsernamePassword.");

        if (config.ContactPoints.Count == 0)
            throw new InfrastructureException("A Cassandra data source needs at least one entry in ContactPoints.");

        Consistency = ParseConsistency(config.Consistency);
        _config = config;
    }

    /// <summary>The consistency level every statement of this source uses.</summary>
    public ConsistencyLevel Consistency { get; }

    /// <summary>
    /// Returns the source's session, connecting on first use.
    /// </summary>
    public ISession GetSession()
    {
        if (_session != null)
            return _session;

        lock (_gate)
        {
            if (_session != null)
                return _session;

            var cluster = BuildCluster();
            try
            {
                _session = cluster.Connect();
                _cluster = cluster;
            }
            catch
            {
                cluster.Dispose();
                throw;
            }

            return _session;
        }
    }

    /// <summary>Shuts the cluster down.</summary>
    public void Dispose()
    {
        lock (_gate)
        {
            _session?.Dispose();
            _cluster?.Dispose();
            _session = null;
            _cluster = null;
        }
    }

    private Cluster BuildCluster()
    {
        var builder = Cluster.Builder()
            .AddContactPoints(_config.ContactPoints.ToArray())
            .WithPort(_config.Port)
            .WithLoadBalancingPolicy(new TokenAwarePolicy(new DCAwareRoundRobinPolicy(_config.LocalDatacenter)))
            .WithQueryOptions(new QueryOptions().SetConsistencyLevel(Consistency));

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
        return new SSLOptions(SslProtocols.Tls12 | SslProtocols.Tls13, true, (_, certificate, _, errors) =>
        {
            if (errors == SslPolicyErrors.None)
                return true;
            if (certificate == null || (errors & ~SslPolicyErrors.RemoteCertificateChainErrors) != 0)
                return false;

            using var chain = new X509Chain();
            chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
            chain.ChainPolicy.CustomTrustStore.Add(ca);
            chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
            return chain.Build(new X509Certificate2(certificate));
        });
    }

    private static ConsistencyLevel ParseConsistency(string value)
        => Enum.TryParse<ConsistencyLevel>(value, ignoreCase: true, out var level)
            ? level
            : throw new InfrastructureException($"'{value}' is not a Cassandra consistency level (e.g. LocalQuorum, LocalOne, Quorum).");
}
