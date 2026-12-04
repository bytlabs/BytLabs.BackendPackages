using BytLabs.DataAccess.Cassandra.Tenancy;
using BytLabs.Infrastructure.Exceptions;
using FluentAssertions;

namespace BytLabs.DataAccess.Cassandra.Test;

public class KeyspaceNamingTests
{
    [Theory]
    [InlineData("mstemplate", "Test", "mstemplate_test")]
    [InlineData("mstemplate", "default", "mstemplate_default")]
    [InlineData("telematics", "acme-logistics", "telematics_acme_logistics")]
    [InlineData("telematics", "Swift Freight", "telematics_swift_freight")]
    [InlineData("telematics", "3pl--north", "telematics_3pl_north")]
    [InlineData("", "3pl", "t_3pl")]
    public void Normalize_produces_valid_keyspace(string prefix, string tenant, string expected)
        => CassandraKeyspaceNaming.Normalize(prefix, tenant).Should().Be(expected);

    [Fact]
    public void Normalize_over_48_chars_throws_and_names_tenant()
        => FluentActions.Invoking(() => CassandraKeyspaceNaming.Normalize(new string('p', 40), "tenant1234"))
            .Should().Throw<InfrastructureException>().WithMessage("*tenant1234*Tenants[].Keyspace*");

    [Fact]
    public void Normalize_tenant_with_no_valid_characters_throws()
        => FluentActions.Invoking(() => CassandraKeyspaceNaming.Normalize("p", "---"))
            .Should().Throw<InfrastructureException>().WithMessage("*'---'*");
}
