using BytLabs.DataAccess.Cassandra.Configuration;
using BytLabs.Infrastructure.Exceptions;
using BytLabs.Multitenancy;
using GuardClauses;

namespace BytLabs.DataAccess.Cassandra.Tenancy;

/// <summary>
/// Maps tenants to their keyspaces (keyspace per tenant) and enforces the source's tenant allow-list,
/// unless the source allows unlisted tenants.
/// </summary>
public sealed class CassandraKeyspaceResolver
{
    private readonly Dictionary<string, string> _keyspaces;
    private readonly Dictionary<string, string> _owners;
    private readonly CassandraDatabaseConfiguration _config;
    private readonly ITenantIdProvider? _tenants;

    /// <summary>
    /// Builds the tenant → keyspace map and validates it.
    /// </summary>
    /// <param name="config">The source configuration (prefix + tenant allow-list).</param>
    /// <param name="tenants">
    /// The current-tenant provider; <c>null</c> for tenant-less use (schema management), where only
    /// <see cref="ResolveFor"/> and <see cref="All"/> are available.
    /// </param>
    /// <exception cref="InfrastructureException">
    /// A keyspace name is invalid, or two tenants map to the same keyspace.
    /// </exception>
    public CassandraKeyspaceResolver(CassandraDatabaseConfiguration config, ITenantIdProvider? tenants)
    {
        GuardClause.ArgumentIsNotNull(config, nameof(config));
        _tenants = tenants;
        _config = config;
        _keyspaces = BuildMap(config);
        _owners = _keyspaces.ToDictionary(pair => pair.Value, pair => pair.Key, StringComparer.Ordinal);
    }

    /// <summary>The keyspace of the current tenant (from <see cref="ITenantIdProvider"/>).</summary>
    /// <exception cref="InfrastructureException">As for <see cref="ResolveFor"/>.</exception>
    public string ResolveCurrent()
        => ResolveFor((_tenants ?? throw new InfrastructureException("This keyspace resolver has no tenant provider.")).GetTenantId().Value);

    /// <summary>
    /// The keyspace of a tenant: the configured one, or, when the source allows unlisted tenants,
    /// <see cref="CassandraKeyspaceNaming.ForUnlisted"/>.
    /// </summary>
    /// <exception cref="InfrastructureException">
    /// The tenant is not configured on this source and unlisted tenants are not allowed, or its name
    /// is the keyspace of a configured tenant.
    /// </exception>
    public string ResolveFor(string tenantId)
    {
        if (_keyspaces.TryGetValue(tenantId, out var keyspace))
            return keyspace;

        if (!_config.AllowUnlistedTenants)
            throw new InfrastructureException($"No Cassandra keyspace configured for tenant '{tenantId}'.");

        keyspace = CassandraKeyspaceNaming.ForUnlisted(_config.KeyspacePrefix, tenantId);
        return _owners.TryGetValue(keyspace, out var owner)
            ? throw new InfrastructureException(
                $"Tenants '{owner}' and '{tenantId}' both map to keyspace '{keyspace}'; list '{tenantId}' in Tenants with its own Keyspace.")
            : keyspace;
    }

    /// <summary>Every configured tenant and its keyspace; unlisted tenants are not included.</summary>
    public IReadOnlyDictionary<string, string> All() => _keyspaces;

    internal static Dictionary<string, string> BuildMap(CassandraDatabaseConfiguration config)
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        var owners = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var tenant in config.Tenants)
        {
            if (string.IsNullOrWhiteSpace(tenant.TenantId))
                throw new InfrastructureException("A Cassandra tenant entry has no TenantId.");

            string keyspace;
            if (tenant.Keyspace != null)
            {
                CassandraKeyspaceNaming.EnsureValid(tenant.Keyspace, tenant.TenantId);
                keyspace = tenant.Keyspace;
            }
            else
            {
                keyspace = CassandraKeyspaceNaming.Normalize(config.KeyspacePrefix, tenant.TenantId);
            }

            if (owners.TryGetValue(keyspace, out var other))
                throw new InfrastructureException(
                    $"Tenants '{other}' and '{tenant.TenantId}' both map to keyspace '{keyspace}'; set Tenants[].Keyspace explicitly for one of them.");

            owners[keyspace] = tenant.TenantId;
            map[tenant.TenantId] = keyspace;
        }

        return map;
    }
}
