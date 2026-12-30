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
    public void Resolver_unlisted_tenant_resolves_when_allowed()
    {
        var config = Config(new CassandraTenantConfiguration { TenantId = "Test" });
        config.AllowUnlistedTenants = true;

        new CassandraKeyspaceResolver(config, new TestTenants("other")).ResolveCurrent().Should().Be("mstemplate_other");
    }

    [Fact]
    public void Resolver_listed_tenant_keeps_its_name_when_unlisted_are_allowed()
    {
        var config = Config(new CassandraTenantConfiguration { TenantId = "Acme-1" });
        config.AllowUnlistedTenants = true;

        new CassandraKeyspaceResolver(config, null).ResolveFor("Acme-1").Should().Be("mstemplate_acme_1");
    }

    [Fact]
    public void Resolver_unlisted_tenant_never_lands_in_a_listed_keyspace()
    {
        var config = Config(new CassandraTenantConfiguration { TenantId = "shared", Keyspace = "mstemplate_other" });
        config.AllowUnlistedTenants = true;

        FluentActions.Invoking(() => new CassandraKeyspaceResolver(config, null).ResolveFor("other"))
            .Should().Throw<InfrastructureException>().WithMessage("*'shared'*'other'*'mstemplate_other'*");
    }

    [Fact]
    public void Resolver_All_lists_listed_tenants_only()
    {
        var config = Config(new CassandraTenantConfiguration { TenantId = "Test" });
        config.AllowUnlistedTenants = true;
        var resolver = new CassandraKeyspaceResolver(config, null);

        resolver.ResolveFor("other");

        resolver.All().Keys.Should().Equal("Test");
    }

    [Fact]
    public void Resolver_All_lists_every_tenant()
        => new CassandraKeyspaceResolver(Config(new CassandraTenantConfiguration { TenantId = "Test" }, new CassandraTenantConfiguration { TenantId = "default" }), new TestTenants("Test"))
            .All().Should().BeEquivalentTo(new Dictionary<string, string> { ["Test"] = "mstemplate_test", ["default"] = "mstemplate_default" });
}
