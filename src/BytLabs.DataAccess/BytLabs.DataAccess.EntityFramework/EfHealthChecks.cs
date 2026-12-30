namespace BytLabs.DataAccess.EntityFramework;

/// <summary>
/// Health-check tags for the Entity Framework data-access package.
/// </summary>
public static class EfHealthChecks
{
    public static string[] Tags = new[] { "health", "db", "ef" };

    /// <summary>
    /// Tags of a named EF data source's check. A database is a dependency, so its check is a
    /// readiness check (<c>/readyz</c>), not a liveness one (<c>/healthz</c>): an outage takes the
    /// instance out of rotation instead of getting it restarted.
    /// </summary>
    public static readonly string[] DataSourceTags = ["ready", "db", "ef"];
}
