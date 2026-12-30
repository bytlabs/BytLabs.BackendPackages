namespace BytLabs.DataAccess.Cassandra.Configuration;

/// <summary>Which server family a Cassandra data source talks to.</summary>
public enum CassandraFlavor
{
    /// <summary>Apache Cassandra (self-hosted, docker).</summary>
    Cassandra,

    /// <summary>Amazon Keyspaces (for Apache Cassandra): TLS on port 9142, asynchronous DDL.</summary>
    Keyspaces
}

/// <summary>How the driver authenticates.</summary>
public enum CassandraAuthMode
{
    /// <summary>No authentication (local docker).</summary>
    None,

    /// <summary>Username and password; on Keyspaces, service-specific credentials.</summary>
    UsernamePassword,

    /// <summary>AWS Signature V4. Not available for the C# driver; see the library docs.</summary>
    AwsSigV4
}

/// <summary>
/// Configuration of one Cassandra / Amazon Keyspaces data source. Bound from
/// <c>DataSources:{name}</c> by default.
/// </summary>
/// <remarks>
/// A Cassandra source is never transactional: <see cref="DatabaseConfiguration.UseTransactions"/>
/// defaults to <c>false</c> here and <c>AddCassandra</c> rejects <c>true</c>.
/// </remarks>
public class CassandraDatabaseConfiguration : DatabaseConfiguration
{
    /// <summary>Initializes the configuration with <c>UseTransactions = false</c>.</summary>
    public CassandraDatabaseConfiguration()
    {
        UseTransactions = false;
    }

    /// <summary>Contact points (host names or IPs). Keyspaces: <c>cassandra.&lt;region&gt;.amazonaws.com</c>.</summary>
    public List<string> ContactPoints { get; set; } = new();

    /// <summary>Native protocol port: 9042 for Cassandra, 9142 for Keyspaces.</summary>
    public int Port { get; set; } = 9042;

    /// <summary>The local datacenter for the load-balancing policy. Keyspaces: the region name.</summary>
    public string LocalDatacenter { get; set; } = "datacenter1";

    /// <summary>Server family; decides keyspace replication DDL and whether DDL is polled until ACTIVE.</summary>
    public CassandraFlavor Flavor { get; set; } = CassandraFlavor.Cassandra;

    /// <summary>Prefix of the per-tenant keyspace names: <c>{KeyspacePrefix}_{tenantId}</c>, normalised.</summary>
    public string KeyspacePrefix { get; set; } = string.Empty;

    /// <summary>
    /// The tenants listed on this source, each with an optional explicit keyspace. Only these may use
    /// it (allow-list), unless <see cref="AllowUnlistedTenants"/> is set.
    /// </summary>
    public List<CassandraTenantConfiguration> Tenants { get; set; } = new();

    /// <summary>
    /// Also accept a tenant that is not in <see cref="Tenants"/>; its keyspace is
    /// <c>CassandraKeyspaceNaming.ForUnlisted</c>. Default <c>false</c>. <c>CreateIfMissing</c> makes
    /// no keyspace for such a tenant at host start. Needs a <see cref="KeyspacePrefix"/> of 1 to 24
    /// characters after cleaning. On a shared cluster, no source's prefix may start with another's followed
    /// by <c>_</c>: <c>app</c> with id <c>logs_acme</c> names the same keyspace as <c>app_logs</c> with id <c>acme</c>.
    /// <para>
    /// Listing a tenant that already has data as an unlisted one would move it to another keyspace:
    /// list it with <c>Keyspace = CassandraKeyspaceNaming.ForUnlisted(prefix, id)</c>.
    /// </para>
    /// </summary>
    public bool AllowUnlistedTenants { get; set; }

    /// <summary>Authentication settings.</summary>
    public CassandraAuthConfiguration Auth { get; set; } = new();

    /// <summary>TLS settings (required for Keyspaces).</summary>
    public CassandraTlsConfiguration Tls { get; set; } = new();

    /// <summary>
    /// Consistency level for every statement, by DataStax <c>ConsistencyLevel</c> name. Default
    /// <c>LocalQuorum</c> (required by Keyspaces for writes).
    /// </summary>
    public string Consistency { get; set; } = "LocalQuorum";

    /// <summary>How long to try one server when connecting. A host name can stand for several servers. Default 2 s.</summary>
    public TimeSpan ConnectTimeout { get; set; } = TimeSpan.FromSeconds(2);

    /// <summary>
    /// The most time one request may take: one append, one batch of <c>AppendBatchAsync</c>, one partition read of
    /// <c>QueryRangeAsync</c> or <c>LatestAsync</c>. It covers the wait for a connection, preparing, the request
    /// and new tries when the server is busy. A call that sends many requests can take longer: its cancellation
    /// token limits the whole call. Schema work waits <see cref="CassandraSchemaConfiguration.ConnectionWait"/> for a
    /// connection and <see cref="CassandraSchemaConfiguration.ActivePollTimeout"/> for a statement instead. Default 5 s.
    /// </summary>
    public TimeSpan RequestTimeout { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>
    /// How long calls fail at once after a failed connect, before a call tries to connect again; also the
    /// longest pause between the driver's attempts to replace a lost connection. Default 10 s.
    /// </summary>
    public TimeSpan ReconnectDelay { get; set; } = TimeSpan.FromSeconds(10);

    /// <summary>Schema creation settings.</summary>
    public CassandraSchemaConfiguration Schema { get; set; } = new();

    /// <summary>Maximum statements per unlogged batch (Keyspaces allows 30).</summary>
    public int MaxBatchSize { get; set; } = 30;

    /// <summary>Maximum batches in flight at once during <c>AppendBatchAsync</c>.</summary>
    public int MaxConcurrentWrites { get; set; } = 32;

    /// <summary>
    /// How many rows <c>DeleteRangeAsync</c> deletes with one statement, at least 1. Amazon Keyspaces refuses
    /// a range delete of more than 1,000 rows. Default 1000.
    /// </summary>
    public int MaxRowsPerDelete { get; set; } = 1000;
}

/// <summary>One tenant allowed on a Cassandra source.</summary>
public class CassandraTenantConfiguration
{
    /// <summary>The tenant identifier (matches <c>TenantId.Value</c>).</summary>
    public string TenantId { get; set; } = null!;

    /// <summary>
    /// Explicit keyspace name; must already be valid (<c>[a-z][a-z0-9_]*</c>, at most 48 characters).
    /// When <c>null</c>, <c>{KeyspacePrefix}_{TenantId}</c> normalised is used.
    /// <para>
    /// A tenant that already has data as an unlisted one must be listed with
    /// <c>CassandraKeyspaceNaming.ForUnlisted(prefix, id)</c> here, or it moves to another keyspace.
    /// </para>
    /// </summary>
    public string? Keyspace { get; set; }
}

/// <summary>Authentication settings of a Cassandra source.</summary>
public class CassandraAuthConfiguration
{
    /// <summary>The authentication mode.</summary>
    public CassandraAuthMode Mode { get; set; } = CassandraAuthMode.None;

    /// <summary>User name for <see cref="CassandraAuthMode.UsernamePassword"/>.</summary>
    public string? Username { get; set; }

    /// <summary>Password for <see cref="CassandraAuthMode.UsernamePassword"/>.</summary>
    public string? Password { get; set; }

    /// <summary>AWS region for <see cref="CassandraAuthMode.AwsSigV4"/>.</summary>
    public string? Region { get; set; }
}

/// <summary>TLS settings of a Cassandra source.</summary>
public class CassandraTlsConfiguration
{
    /// <summary>Whether to connect over TLS (Keyspaces: always).</summary>
    public bool Enabled { get; set; }

    /// <summary>
    /// Path to a PEM/DER certificate of a CA to trust as well, for a server whose certificate comes from a CA of
    /// your own. When <c>null</c>, only the operating system's trust store is used, which is right for Keyspaces.
    /// </summary>
    public string? CaCertificatePath { get; set; }
}

/// <summary>Schema creation settings of a Cassandra source.</summary>
public class CassandraSchemaConfiguration
{
    /// <summary>
    /// Create every configured tenant's keyspace and tables at host start. For development and
    /// tests; in production apply <c>ICassandraSchemaManager.GenerateCql</c> out of band.
    /// </summary>
    public bool CreateIfMissing { get; set; }

    /// <summary>
    /// Create a tenant's keyspace and tables the first time a time-series repository is used for it, unlisted
    /// tenants included. For development and tests only. Never use it in production: any tenant key that reaches
    /// a request would make a keyspace. Default <c>false</c>.
    /// </summary>
    public bool CreateOnFirstUse { get; set; }

    /// <summary>Replication factor of keyspaces created on Apache Cassandra (SimpleStrategy).</summary>
    public int ReplicationFactor { get; set; } = 1;

    /// <summary>
    /// How long schema work waits for the source's connection, in place of
    /// <see cref="CassandraDatabaseConfiguration.RequestTimeout"/>: it is often the first to need one, and the
    /// first connection to Amazon Keyspaces can take longer than that. A connect that fails ends the wait at once.
    /// Default 30 s.
    /// </summary>
    public TimeSpan ConnectionWait { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// How long to wait for a schema statement to be answered, for Keyspaces to take it when it is busy, and
    /// then for the change to be ready: each on its own.
    /// </summary>
    public TimeSpan ActivePollTimeout { get; set; } = TimeSpan.FromMinutes(2);
}
