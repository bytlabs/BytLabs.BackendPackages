using BytLabs.Application.DataAccess;
using BytLabs.Application.UserContext;
using BytLabs.DataAccess.Builder;
using BytLabs.DataAccess.EntityFramework.Configuration;
using BytLabs.DataAccess.UnitOfWork;
using BytLabs.Domain.Entities;
using BytLabs.Infrastructure.Exceptions;
using BytLabs.Multitenancy;
using GuardClauses;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace BytLabs.DataAccess.EntityFramework.Builder;

/// <summary>
/// Registration logic shared by the builder and the legacy entry points.
/// </summary>
internal static class EfRegistration
{
    internal const string Provider = "EntityFramework";

    internal static EfDataSourceBuilder<TDbContext> AddSource<TDbContext>(
        IDataAccessBuilder builder,
        string name,
        EfDatabaseConfiguration config,
        Action<DbContextOptionsBuilder, string> configureProvider,
        bool legacy = false)
        where TDbContext : DbContext
    {
        GuardClause.ArgumentIsNotNull(builder, nameof(builder));
        GuardClause.ArgumentIsNotNull(name, nameof(name));
        GuardClause.ArgumentIsNotNull(config, nameof(config));
        GuardClause.ArgumentIsNotNull(configureProvider, nameof(configureProvider));

        if (!config.UseTransactions)
            throw new InfrastructureException(
                "BytLabs.DataAccess.EntityFramework requires UseTransactions to be true: " +
                "SaveChanges runs inside the unit-of-work commit driven by the command transaction decorator.");

        builder.RegisterDataSourceCore(new DataSourceDescriptor(name, Provider, true, legacy), config);

        var services = builder.Services;
        services.AddKeyedSingleton(name, config);
        services.AddKeyedSingleton(name, new EfDatabaseFactory<TDbContext>(config, configureProvider));
        services.AddKeyedScoped<DbContext>(name, (sp, key) =>
            sp.GetRequiredKeyedService<EfDatabaseFactory<TDbContext>>(key)
                .GetDbContextForTenant(sp.GetRequiredService<ITenantIdProvider>().GetTenantId()));
        services.AddKeyedScoped<TDbContext>(name, (sp, key) => (TDbContext)sp.GetRequiredKeyedService<DbContext>(key));
        services.AddKeyedScoped<IDataSourceUnitOfWork>(name, (sp, key) =>
            new EfUnitOfWork(sp.GetRequiredKeyedService<DbContext>(key), name));
        services.AddScoped<IDataSourceUnitOfWork>(sp => sp.GetRequiredKeyedService<IDataSourceUnitOfWork>(name));

        // Un-keyed aliases, kept only while this is the only EF source, so existing code that
        // injects DbContext / its own context / EfUnitOfWork keeps working.
        builder.ApplySoleSourceAliases(Provider,
            ServiceDescriptor.Singleton(config),
            ServiceDescriptor.Singleton(sp => sp.GetRequiredKeyedService<EfDatabaseFactory<TDbContext>>(name)),
            ServiceDescriptor.Scoped<DbContext>(sp => sp.GetRequiredKeyedService<DbContext>(name)),
            ServiceDescriptor.Scoped(sp => sp.GetRequiredKeyedService<TDbContext>(name)),
            ServiceDescriptor.Scoped(sp => (EfUnitOfWork)sp.GetRequiredKeyedService<IDataSourceUnitOfWork>(name)));

        if (legacy)
        {
            // AddEntityFrameworkDatabase has always registered the stock DbContext check, named after
            // the context type. Keep that name so existing health endpoints and probes see no change.
            services.AddHealthChecks().AddDbContextCheck<TDbContext>();
            return new EfDataSourceBuilder<TDbContext>(builder, name);
        }

        services.AddHealthChecks().Add(new HealthCheckRegistration(
            $"ef:{name}",
            sp => new EfDataSourceHealthCheck<TDbContext>(
                sp.GetRequiredKeyedService<EfDatabaseConfiguration>(name),
                sp.GetRequiredKeyedService<EfDatabaseFactory<TDbContext>>(name),
                name),
            failureStatus: null,
            tags: EfHealthChecks.DataSourceTags));

        return new EfDataSourceBuilder<TDbContext>(builder, name);
    }

    internal static void AddRepository<TEntity, TIdentity>(IDataAccessBuilder builder, string? sourceName)
        where TEntity : class, IAggregateRoot<TIdentity>
    {
        var services = builder.Services;

        // A null source name means "no EF source registered yet" (legacy AddEfRepository called
        // before AddEntityFrameworkDatabase): resolve the un-keyed DbContext as before.
        DbContext Resolve(IServiceProvider sp) => sourceName == null
            ? sp.GetRequiredService<DbContext>()
            : sp.GetRequiredKeyedService<DbContext>(sourceName);

        if (sourceName != null)
            builder.Registry.BindEntity(typeof(TEntity), sourceName);

        // Write side: tracked repository + domain-event dispatch decorator.
        services.TryAddScoped<IRepository<TEntity, TIdentity>>(sp =>
            new EfRepository<TEntity, TIdentity>(Resolve(sp), sp.GetRequiredService<IUserContextProvider>()));
        services.AddDomainEventsDecorator<TEntity, TIdentity>();

        // Read side: a no-tracking queryable over the current tenant's DbContext, for queries only.
        // The DbSet is resolved by locating the model's entity type by CLR type name and invoking the
        // parameterless DbContext.Set<T>() for that exact CLR type — rather than Set<TEntity>()
        // directly. This avoids "Cannot create a DbSet ... not part of the model" failures when the
        // model's mapped CLR type does not match the requested TEntity by identity.
        services.TryAddScoped<IQueryable<TEntity>>(sp =>
        {
            var efDatabase = Resolve(sp);

            var entityType = efDatabase.Model.GetEntityTypes()
                .FirstOrDefault(e => e.ClrType.Name == typeof(TEntity).Name);

            if (entityType == null)
                throw new InvalidOperationException($"Entity {typeof(TEntity).Name} not found.");

            var dbSetMethod = typeof(DbContext).GetMethods()
                .First(m => m.Name == nameof(DbContext.Set)
                            && m.GetGenericArguments().Length == 1
                            && m.GetParameters().Length == 0);

            var genericMethod = dbSetMethod.MakeGenericMethod(entityType.ClrType);

            var dbSet = genericMethod.Invoke(efDatabase, null)!;

            return ((IQueryable<TEntity>)dbSet).AsNoTracking();
        });
    }
}

/// <summary>
/// Health check for one EF data source: can every configured tenant's database be reached.
/// </summary>
/// <remarks>
/// It checks the configured tenants rather than the request's tenant, because health endpoints are
/// called by probes that send no tenant; resolving the request tenant there always fails.
/// </remarks>
internal sealed class EfDataSourceHealthCheck<TDbContext>(
    EfDatabaseConfiguration config,
    EfDatabaseFactory<TDbContext> factory,
    string sourceName) : IHealthCheck
    where TDbContext : DbContext
{
    public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
    {
        var failed = new List<string>();
        Exception? firstError = null;
        foreach (var tenant in config.Tenants)
        {
            try
            {
                await using var db = factory.GetDbContextForTenant(new TenantId(tenant.TenantId));
                if (!await db.Database.CanConnectAsync(cancellationToken))
                    failed.Add(tenant.TenantId);
            }
            catch (Exception ex)
            {
                firstError ??= ex;
                failed.Add(tenant.TenantId);
            }
        }

        return failed.Count == 0
            ? HealthCheckResult.Healthy()
            : new HealthCheckResult(
                context.Registration.FailureStatus,
                $"EF data source '{sourceName}' cannot connect for tenant(s) {string.Join(", ", failed.Select(t => $"'{t}'"))}.",
                firstError);
    }
}
