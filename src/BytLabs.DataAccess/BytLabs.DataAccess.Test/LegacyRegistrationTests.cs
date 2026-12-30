using BytLabs.Application.DataAccess;
using BytLabs.DataAccess.Builder;
using BytLabs.DataAccess.EntityFramework;
using BytLabs.DataAccess.EntityFramework.Configuration;
using BytLabs.DataAccess.MongoDB;
using BytLabs.DataAccess.MongoDB.Configuration;
using BytLabs.DataAccess.UnitOfWork;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Options;

namespace BytLabs.DataAccess.Test;

/// <summary>
/// Apps written before data sources existed call the old single-provider entry points. Upgrading
/// the packages must not change what those apps get.
/// </summary>
public class LegacyRegistrationTests
{
    public sealed class LegacyAggregate : BytLabs.Domain.Entities.AggregateRootBase<Guid>
    {
        public LegacyAggregate() : base(Guid.NewGuid()) { }
    }

    private sealed class LegacyDbContext(DbContextOptions<LegacyDbContext> options) : DbContext(options);

    private static EfDatabaseConfiguration EfConfig() => new()
    {
        UseTransactions = true,
        Tenants = { new EfTenantConfiguration { TenantId = "t", ConnectionString = "Data Source=:memory:" } }
    };

    private static MongoDatabaseConfiguration MongoConfig(bool useTransactions) => new()
    {
        DatabaseName = "legacy",
        ConnectionString = "mongodb://localhost:27017",
        UseTransactions = useTransactions
    };

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Calling_both_legacy_entry_points_still_registers_and_validates(bool mongoTransactions)
    {
        var services = new ServiceCollection();

        services.AddEntityFrameworkDatabase<LegacyDbContext>(EfConfig(), (o, c) => o.UseSqlite(c));
        services.AddMongoDatabase(MongoConfig(mongoTransactions));

        var registry = services.AddDataAccess().Registry;
        registry.Sources.Select(s => s.Name).Should().BeEquivalentTo(
            new[] { "EntityFrameworkDefault", "MongoDefault" });
        FluentActions.Invoking(registry.Validate).Should().NotThrow();
    }

    [Fact]
    public void Legacy_ef_keeps_the_health_check_named_after_the_context()
    {
        var services = new ServiceCollection();
        services.AddEntityFrameworkDatabase<LegacyDbContext>(EfConfig(), (o, c) => o.UseSqlite(c));

        HealthCheckNames(services).Should().Equal(nameof(LegacyDbContext));
    }

    [Fact]
    public void Legacy_mongo_adds_no_health_check()
    {
        var services = new ServiceCollection();
        services.AddMongoDatabase(MongoConfig(useTransactions: false));

        HealthCheckNames(services).Should().BeEmpty();
    }

    [Fact]
    public void Named_sources_get_prefixed_health_checks()
    {
        var services = new ServiceCollection();
        services.AddDataAccess()
            .AddEntityFramework<LegacyDbContext>("Primary", EfConfig(), (o, c) => o.UseSqlite(c))
            .AddMongo("Docs", MongoConfig(useTransactions: false));

        HealthCheckNames(services).Should().BeEquivalentTo(new[] { "ef:Primary", "mongo:Docs" });
    }

    [Fact]
    public void Legacy_source_does_not_silence_the_guard_for_a_builder_source()
    {
        var services = new ServiceCollection();
        services.AddMongoDatabase(MongoConfig(useTransactions: true));
        services.AddDataAccess().AddEntityFramework<LegacyDbContext>("Orders", EfConfig(), (o, c) => o.UseSqlite(c));

        FluentActions.Invoking(services.AddDataAccess().Registry.Validate)
            .Should().Throw<BytLabs.Infrastructure.Exceptions.InfrastructureException>().WithMessage("*AllowNonAtomicMultiSourceCommit*");
    }

    [Fact]
    public void Registering_the_same_legacy_repository_twice_is_still_allowed()
    {
        var services = new ServiceCollection();
        services.AddEntityFrameworkDatabase<LegacyDbContext>(EfConfig(), (o, c) => o.UseSqlite(c));

        FluentActions.Invoking(() => services.AddEfRepository<LegacyAggregate, Guid>().AddEfRepository<LegacyAggregate, Guid>())
            .Should().NotThrow();
        services.Count(d => d.ServiceType == typeof(IRepository<LegacyAggregate, Guid>)).Should().Be(1);
    }

    [Fact]
    public void Legacy_mongo_still_registers_the_health_check_service()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddMongoDatabase(MongoConfig(useTransactions: false));

        using var provider = services.BuildServiceProvider();
        provider.GetService<HealthCheckService>().Should().NotBeNull();
    }

    [Fact]
    public void Named_source_checks_are_readiness_checks_not_liveness_checks()
    {
        // BytLabs.Observability serves "health"-tagged checks on /healthz (liveness) and "ready" on
        // /readyz. A database outage must make the pod not-ready, not get it restarted.
        var services = new ServiceCollection();
        services.AddDataAccess()
            .AddEntityFramework<LegacyDbContext>("Primary", EfConfig(), (o, c) => o.UseSqlite(c))
            .AddMongo("Docs", MongoConfig(useTransactions: false));

        using var provider = services.BuildServiceProvider();
        var registrations = provider.GetRequiredService<IOptions<HealthCheckServiceOptions>>().Value.Registrations;
        registrations.Should().OnlyContain(r => r.Tags.Contains("ready") && !r.Tags.Contains("health"));
    }

    private static IEnumerable<string> HealthCheckNames(IServiceCollection services)
    {
        using var provider = services.BuildServiceProvider();
        return provider.GetRequiredService<IOptions<HealthCheckServiceOptions>>()
            .Value.Registrations.Select(r => r.Name).ToList();
    }
}
