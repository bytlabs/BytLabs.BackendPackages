using BytLabs.DataAccess.Cassandra.Configuration;
using BytLabs.DataAccess.Cassandra.Session;
using FluentAssertions;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace BytLabs.DataAccess.Cassandra.Test;

[Collection("cassandra")]
public class SessionTests(CassandraFixture cassandra)
{
    [Fact, Trait("Category", "Cassandra")]
    public async Task Session_connects_and_health_check_is_healthy()
    {
        using var factory = new CassandraSessionFactory(cassandra.Config("bytlabs_it", "Test"));
        var check = new CassandraHealthCheck(factory);

        var result = await check.CheckHealthAsync(new HealthCheckContext
        {
            Registration = new HealthCheckRegistration("cassandra:test", check, HealthStatus.Unhealthy, null)
        });

        result.Status.Should().Be(HealthStatus.Healthy, result.Exception?.ToString());
        factory.GetSession().Keyspace.Should().BeNullOrEmpty();
    }
}

public class SessionFactoryConfigTests
{
    [Fact]
    public void AwsSigV4_is_rejected_with_guidance()
    {
        var config = new CassandraDatabaseConfiguration
        {
            ContactPoints = ["cassandra.eu-west-1.amazonaws.com"],
            LocalDatacenter = "eu-west-1",
            Auth = { Mode = CassandraAuthMode.AwsSigV4, Region = "eu-west-1" },
        };

        FluentActions.Invoking(() => new CassandraSessionFactory(config))
            .Should().Throw<NotSupportedException>().WithMessage("*UsernamePassword*");
    }
}
