using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace BytLabs.DataAccess.Builder;

/// <summary>
/// The root <see cref="IDataAccessBuilder"/> returned by
/// <see cref="ServiceCollectionExtensions.AddDataAccess"/>.
/// </summary>
internal sealed class DataAccessBuilder(IServiceCollection services, IConfiguration? configuration, DataSourceRegistry registry)
    : IDataAccessBuilder
{
    public IServiceCollection Services { get; } = services;

    public IConfiguration? Configuration { get; } = configuration;

    public DataSourceRegistry Registry { get; } = registry;

    public IDataAccessBuilder AllowNonAtomicMultiSourceCommit()
    {
        Registry.AllowNonAtomicMultiSourceCommit = true;
        return this;
    }
}
