using BytLabs.Multitenancy;

namespace BytLabs.DataAccess.Cassandra.Test;

/// <summary>A tenant provider whose tenant can be switched by the test.</summary>
public sealed class TestTenants(string tenantId) : ITenantIdProvider
{
    public string Current { get; set; } = tenantId;

    public TenantId GetTenantId() => new(Current);
}
