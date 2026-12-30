using BytLabs.DataAccess.Cassandra.Session;
using Cassandra;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace BytLabs.DataAccess.Cassandra;

/// <summary>
/// Health check for a Cassandra source: <c>SELECT now() FROM system.local</c>. A failure names the kinds of error,
/// without their messages.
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
            // Not the exception itself: what Amazon Keyspaces answers can name the user and the AWS account.
            return new HealthCheckResult(context.Registration?.FailureStatus ?? HealthStatus.Unhealthy,
                $"Cassandra query failed ({CassandraConnectionStarter.KindsOf(ex)}).");
        }
    }
}
