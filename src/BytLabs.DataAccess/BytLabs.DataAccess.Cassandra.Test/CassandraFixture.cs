using BytLabs.DataAccess.Cassandra.Configuration;
using Testcontainers.Cassandra;

namespace BytLabs.DataAccess.Cassandra.Test;

/// <summary>
/// One <c>cassandra:5</c> container for every test in the "cassandra" collection.
/// </summary>
public sealed class CassandraFixture : IAsyncLifetime
{
    private readonly CassandraContainer _container = new CassandraBuilder("cassandra:5")
        // Small footprint (~600 MB): CI agents and dev machines rarely have the 1-2 GB a default node wants.
        .WithEnvironment("MAX_HEAP_SIZE", "200M")
        .WithEnvironment("HEAP_NEWSIZE", "50M")
        .WithEnvironment("JVM_EXTRA_OPTS",
            "-XX:-AlwaysPreTouch -XX:MaxDirectMemorySize=64M -XX:ParallelGCThreads=1 -XX:ConcGCThreads=1 " +
            "-XX:ReservedCodeCacheSize=48M -XX:TieredStopAtLevel=1 -XX:CICompilerCount=1 -XX:MaxMetaspaceSize=128M -XX:-UseNUMA")
        .Build();

    public string ContactPoint => _container.Hostname;

    public int Port => _container.GetMappedPublicPort(9042);

    // Testcontainers.Cassandra configures the node with GossipingPropertyFileSnitch in "dc1".
    public string LocalDatacenter => "dc1";

    /// <summary>A configuration pointing at the container, with the given tenants.</summary>
    public CassandraDatabaseConfiguration Config(string prefix, params string[] tenants) => new()
    {
        ContactPoints = [ContactPoint],
        Port = Port,
        LocalDatacenter = LocalDatacenter,
        KeyspacePrefix = prefix,
        Consistency = "LocalOne",
        Tenants = tenants.Select(t => new CassandraTenantConfiguration { TenantId = t }).ToList(),
    };

    public Task InitializeAsync() => _container.StartAsync();

    public Task DisposeAsync() => _container.DisposeAsync().AsTask();
}

[CollectionDefinition("cassandra")]
public sealed class CassandraCollection : ICollectionFixture<CassandraFixture>
{
}
