using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace BytLabs.DataAccess.Builder;

/// <summary>
/// Root of the fluent data-access registration. Provider packages add <c>AddXxx(name, …)</c>
/// extensions that register a named data source and return a source builder which is itself an
/// <see cref="IDataAccessBuilder"/>, so the chain continues to the next source.
/// </summary>
public interface IDataAccessBuilder
{
    /// <summary>Gets the service collection being configured.</summary>
    IServiceCollection Services { get; }

    /// <summary>Gets the configuration sources bind from (<c>DataSources:{name}</c> by default), if any.</summary>
    IConfiguration? Configuration { get; }

    /// <summary>Gets the registry of data sources and entity bindings.</summary>
    DataSourceRegistry Registry { get; }

    /// <summary>
    /// Allows more than one transactional data source. They are committed one after the other in
    /// registration order, best-effort: if a later commit fails, earlier ones stay committed.
    /// There is no distributed transaction.
    /// </summary>
    IDataAccessBuilder AllowNonAtomicMultiSourceCommit();
}
