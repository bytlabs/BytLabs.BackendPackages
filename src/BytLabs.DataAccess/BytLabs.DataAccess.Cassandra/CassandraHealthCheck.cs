using BytLabs.DataAccess.Cassandra.Session;
using Cassandra;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace BytLabs.DataAccess.Cassandra;

/// <summary>
/// Health check for a Cassandra source: <c>SELECT now() FROM system.local</c>.
/// </summary>
public sealed class CassandraHealthCheck(CassandraSessionFactory sessions) : IHealthCheck
{
    /// <inheritdoc />
    public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
    {
        try
        {
            await sessions.ExecuteAsync(new SimpleStatement("SELECT now() FROM system.local").SetIdempotence(true), cancellationToken);
            return HealthCheckResult.Healthy();
        }
        catch (Exception ex)
        {
            return new HealthCheckResult(context.Registration?.FailureStatus ?? HealthStatus.Unhealthy, "Cassandra query failed.", ex);
        }
    }
}
