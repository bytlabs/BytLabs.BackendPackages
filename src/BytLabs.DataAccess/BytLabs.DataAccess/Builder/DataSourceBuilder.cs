using GuardClauses;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace BytLabs.DataAccess.Builder;

/// <summary>
/// Base class for provider-specific source builders. Delegates every
/// <see cref="IDataAccessBuilder"/> member to the root builder, so a chain can move on to the
/// next source at any point.
/// </summary>
public abstract class DataSourceBuilder : IDataAccessBuilder
{
    private readonly IDataAccessBuilder _root;

    /// <summary>
    /// Initializes a new source builder.
    /// </summary>
    /// <param name="root">The builder this source was added to.</param>
    /// <param name="name">The source name.</param>
    protected DataSourceBuilder(IDataAccessBuilder root, string name)
    {
        GuardClause.ArgumentIsNotNull(root, nameof(root));
        GuardClause.ArgumentIsNotNull(name, nameof(name));
        _root = root;
        Name = name;
    }

    /// <summary>Gets the source name (also the key of its keyed services).</summary>
    public string Name { get; }

    /// <inheritdoc />
    public IServiceCollection Services => _root.Services;

    /// <inheritdoc />
    public IConfiguration? Configuration => _root.Configuration;

    /// <inheritdoc />
    public DataSourceRegistry Registry => _root.Registry;

    /// <inheritdoc />
    public IDataAccessBuilder AllowNonAtomicMultiSourceCommit() => _root.AllowNonAtomicMultiSourceCommit();

    /// <summary>
    /// Returns the configuration section this source binds from — <paramref name="overrideSection"/>
    /// or <c>DataSources:{Name}</c> — or <c>null</c> when there is no configuration or the section does not exist.
    /// </summary>
    protected IConfigurationSection? SectionFor(string? overrideSection)
        => SectionFor(Configuration, Name, overrideSection);

    /// <summary>
    /// Returns <paramref name="overrideSection"/> or <c>DataSources:{name}</c> from
    /// <paramref name="configuration"/> when it exists; otherwise <c>null</c>.
    /// </summary>
    public static IConfigurationSection? SectionFor(IConfiguration? configuration, string name, string? overrideSection)
    {
        var section = configuration?.GetSection(DefaultSectionPath(name, overrideSection));
        return section != null && section.Exists() ? section : null;
    }

    /// <summary>
    /// The section path a source binds from: <paramref name="overrideSection"/> or <c>DataSources:{name}</c>.
    /// </summary>
    public static string DefaultSectionPath(string name, string? overrideSection) => overrideSection ?? $"DataSources:{name}";
}
