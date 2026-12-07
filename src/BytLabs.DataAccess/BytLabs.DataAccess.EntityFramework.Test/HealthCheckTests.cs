using BytLabs.DataAccess.EntityFramework.Configuration;
using BytLabs.DataAccess.EntityFramework.Test.Domain;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace BytLabs.DataAccess.EntityFramework.Test;

/// <summary>
/// A liveness probe hits the health endpoint with no tenant header. A data source's health must
/// not depend on resolving the request's tenant.
/// </summary>
public class HealthCheckTests
{
    private static ServiceProvider Build(params (string Tenant, string Connection)[] tenants)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        // Deliberately no multitenancy / tenant resolver: there is no request tenant here.
        var config = new EfDatabaseConfiguration { UseTransactions = true };
        foreach (var (tenant, connection) in tenants)
            config.Tenants.Add(new EfTenantConfiguration { TenantId = tenant, ConnectionString = connection });

        services.AddDataAccess()
            .AddEntityFramework<TestDbContext>("Primary", config, (o, c) => o.UseSqlite(c))
            .WithRepository<OrderAggregate, Guid>();
        return services.BuildServiceProvider();
    }

    [Fact]
    public async Task Named_source_is_healthy_without_a_request_tenant()
    {
        using var provider = Build(("a", "Data Source=:memory:"), ("b", "Data Source=:memory:"));

        var report = await provider.GetRequiredService<HealthCheckService>().CheckHealthAsync();

        report.Entries["ef:Primary"].Status.Should().Be(HealthStatus.Healthy);
    }

    [Fact]
    public async Task Named_source_reports_the_tenant_that_cannot_connect()
    {
        var missing = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"), "nope.db");
        using var provider = Build(("a", "Data Source=:memory:"), ("broken", $"Data Source={missing};Mode=ReadOnly"));

        var report = await provider.GetRequiredService<HealthCheckService>().CheckHealthAsync();

        report.Entries["ef:Primary"].Status.Should().Be(HealthStatus.Unhealthy);
        report.Entries["ef:Primary"].Description.Should().Contain("'broken'");
    }
}
