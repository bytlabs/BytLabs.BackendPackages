namespace BytLabs.DataAccess.MongoDB;

public static class MongoHealthChecks
{
    public static string[] Tags = new[] { "health",
                                            "db",
                                            "mongo"
                                        };

    /// <summary>
    /// Tags of a named MongoDB data source's check: a readiness check (<c>/readyz</c>), not a
    /// liveness one, so an outage takes the instance out of rotation instead of restarting it.
    /// </summary>
    public static readonly string[] DataSourceTags = ["ready", "db", "mongo"];
}