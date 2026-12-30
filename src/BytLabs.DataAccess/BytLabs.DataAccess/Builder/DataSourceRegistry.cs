using BytLabs.Infrastructure.Exceptions;
using GuardClauses;
using Microsoft.Extensions.Configuration;

namespace BytLabs.DataAccess.Builder;

/// <summary>
/// Describes one named data source registered through <see cref="IDataAccessBuilder"/>.
/// </summary>
/// <param name="Name">The source name (unique, case-insensitive); also the key of its keyed services.</param>
/// <param name="Provider">The provider kind, e.g. <c>EntityFramework</c>, <c>MongoDB</c>, <c>Cassandra</c>.</param>
/// <param name="IsTransactional">Whether the source takes part in the command transaction.</param>
public sealed record DataSourceDescriptor(string Name, string Provider, bool IsTransactional, bool IsLegacy = false);

/// <summary>
/// The set of data sources a service registered, and which entity is bound to which source.
/// One instance per <see cref="Microsoft.Extensions.DependencyInjection.IServiceCollection"/>.
/// </summary>
public sealed class DataSourceRegistry
{
    private readonly List<DataSourceDescriptor> _sources = new();
    private readonly Dictionary<Type, string> _entityBindings = new();

    /// <summary>
    /// Gets the registered sources in registration order.
    /// </summary>
    public IReadOnlyList<DataSourceDescriptor> Sources => _sources;

    /// <summary>
    /// Gets whether several transactional sources are allowed. They then commit one after the
    /// other, in registration order, with no atomicity across them.
    /// </summary>
    public bool AllowNonAtomicMultiSourceCommit { get; internal set; }

    /// <summary>
    /// The configuration the first <c>AddDataAccess</c> call received, reused by later calls.
    /// </summary>
    internal IConfiguration? Configuration { get; set; }

    /// <summary>
    /// Un-keyed alias descriptors each provider registered while it had a single source.
    /// </summary>
    internal Dictionary<string, List<Microsoft.Extensions.DependencyInjection.ServiceDescriptor>> SoleSourceAliases { get; }
        = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Registers a data source.
    /// </summary>
    /// <exception cref="InfrastructureException">A source with the same name (case-insensitive) exists.</exception>
    public void AddSource(DataSourceDescriptor descriptor)
    {
        GuardClause.ArgumentIsNotNull(descriptor, nameof(descriptor));
        if (_sources.Any(s => string.Equals(s.Name, descriptor.Name, StringComparison.OrdinalIgnoreCase)))
            throw new InfrastructureException($"Data source '{descriptor.Name}' is already registered.");

        _sources.Add(descriptor);
    }

    /// <summary>
    /// Binds an entity (aggregate or time-series point) type to a data source.
    /// </summary>
    /// <exception cref="InfrastructureException">The entity is already bound to a source.</exception>
    public void BindEntity(Type entity, string sourceName)
    {
        GuardClause.ArgumentIsNotNull(entity, nameof(entity));
        GuardClause.ArgumentIsNotNull(sourceName, nameof(sourceName));
        if (_entityBindings.TryGetValue(entity, out var other))
            throw new InfrastructureException($"'{entity.Name}' is already bound to data source '{other}'.");

        _entityBindings[entity] = sourceName;
    }

    /// <summary>
    /// Returns the name of the source an entity is bound to, or <c>null</c>.
    /// </summary>
    public string? FindSourceFor(Type entity)
        => _entityBindings.TryGetValue(entity, out var name) ? name : null;

    /// <summary>
    /// Returns the sources of one provider kind, in registration order.
    /// </summary>
    public IReadOnlyList<DataSourceDescriptor> SourcesOf(string provider)
        => _sources.Where(s => string.Equals(s.Provider, provider, StringComparison.OrdinalIgnoreCase)).ToList();

    /// <summary>
    /// Checks the registration as a whole.
    /// </summary>
    /// <exception cref="InfrastructureException">
    /// More than one transactional source is registered without
    /// <see cref="IDataAccessBuilder.AllowNonAtomicMultiSourceCommit"/>.
    /// </exception>
    public void Validate()
    {
        var transactional = _sources.Where(s => s.IsTransactional).ToList();
        // Sources added by the pre-builder entry points (AddEntityFrameworkDatabase/AddMongoDatabase)
        // may share a service, as they always could; any other mix needs the explicit opt-in.
        if (transactional.Count > 1 && !AllowNonAtomicMultiSourceCommit && !transactional.All(s => s.IsLegacy))
            throw new InfrastructureException(
                $"Data sources {string.Join(", ", transactional.Select(s => $"'{s.Name}'"))} are all transactional. " +
                "Only one data source can own the command transaction; there is no atomic commit across sources. " +
                "Call AllowNonAtomicMultiSourceCommit() to commit them one after the other, best-effort, in registration order.");
    }
}
