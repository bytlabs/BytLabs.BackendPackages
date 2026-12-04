using BytLabs.DataAccess.Cassandra.Configuration;
using BytLabs.DataAccess.Cassandra.Tenancy;
using BytLabs.Infrastructure.Exceptions;
using FluentAssertions;

namespace BytLabs.DataAccess.Cassandra.Test;

public class KeyspaceResolverTests
{
    private static CassandraDatabaseConfiguration Config(params CassandraTenantConfiguration[] tenants) => new()
    {
        KeyspacePrefix = "mstemplate",
        Tenants = tenants.ToList(),
    };

    [Fact]
    public void Resolver_resolves_current_tenant()
        => new CassandraKeyspaceResolver(Config(new CassandraTenantConfiguration { TenantId = "Test" }), new TestTenants("Test"))
            .ResolveCurrent().Should().Be("mstemplate_test");

    [Fact]
    public void Resolver_unknown_tenant_throws()
        => FluentActions.Invoking(() => new CassandraKeyspaceResolver(Config(new CassandraTenantConfiguration { TenantId = "Test" }), new TestTenants("Other")).ResolveCurrent())
            .Should().Throw<InfrastructureException>().WithMessage("No Cassandra keyspace configured for tenant 'Other'.");

    [Fact]
    public void Resolver_explicit_keyspace_wins()
        => new CassandraKeyspaceResolver(Config(new CassandraTenantConfiguration { TenantId = "default", Keyspace = "mstemplate_shared_default" }), new TestTenants("default"))
            .ResolveFor("default").Should().Be("mstemplate_shared_default");

    [Fact]
    public void Resolver_two_tenants_same_keyspace_throws()
        => FluentActions.Invoking(() => new CassandraKeyspaceResolver(Config(new CassandraTenantConfiguration { TenantId = "Acme-1" }, new CassandraTenantConfiguration { TenantId = "acme 1" }), new TestTenants("Acme-1")))
            .Should().Throw<InfrastructureException>().WithMessage("*Acme-1*acme 1*");

    [Fact]
    public void Resolver_invalid_explicit_keyspace_throws()
        => FluentActions.Invoking(() => new CassandraKeyspaceResolver(Config(new CassandraTenantConfiguration { TenantId = "x", Keyspace = "Bad-Name" }), new TestTenants("x")))
            .Should().Throw<InfrastructureException>().WithMessage("*Bad-Name*");

    [Fact]
    public void Resolver_All_lists_every_tenant()
        => new CassandraKeyspaceResolver(Config(new CassandraTenantConfiguration { TenantId = "Test" }, new CassandraTenantConfiguration { TenantId = "default" }), new TestTenants("Test"))
            .All().Should().BeEquivalentTo(new Dictionary<string, string> { ["Test"] = "mstemplate_test", ["default"] = "mstemplate_default" });
}
