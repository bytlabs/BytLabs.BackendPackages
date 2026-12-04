using BytLabs.Application;
using BytLabs.Application.CQS.Commands;
using BytLabs.Application.DataAccess;
using BytLabs.Application.UserContext;
using BytLabs.DataAccess.EntityFramework.Configuration;
using BytLabs.DataAccess.EntityFramework.Test.Domain;
using BytLabs.Infrastructure.Exceptions;
using BytLabs.Multitenancy;
using BytLabs.Multitenancy.Resolvers;
using FluentAssertions;
using MediatR;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Moq;

namespace BytLabs.DataAccess.EntityFramework.Test;

public class MultiSourceTests : IDisposable
{
    private readonly string _tenant = "tenant-" + Guid.NewGuid().ToString("N");
    private readonly SqliteConnection _connA = TestServiceFactory.OpenConnection();
    private readonly SqliteConnection _connB = TestServiceFactory.OpenConnection();

    public record CreateOrderAndProduct(Guid OrderId, Guid ProductId) : ICommand;

    public class CreateOrderAndProductHandler(
        IRepository<OrderAggregate, Guid> orders,
        IRepository<ProductAggregate, Guid> products) : ICommandHandler<CreateOrderAndProduct>
    {
        public async Task Handle(CreateOrderAndProduct request, CancellationToken cancellationToken)
        {
            await orders.InsertAsync(new OrderAggregate(request.OrderId, "Ann", 5m), cancellationToken);
            await products.InsertAsync(new ProductAggregate(request.ProductId, "Widget", 5m), cancellationToken);
        }
    }

    private EfDatabaseConfiguration Config(SqliteConnection conn) => new()
    {
        UseTransactions = true,
        Tenants = { new EfTenantConfiguration { TenantId = _tenant, ConnectionString = conn.ConnectionString } }
    };

    private IServiceCollection BaseServices()
    {
        var services = new ServiceCollection();
        services.AddFakeLogging();
        services.AddMultitenancy()
            .AddResolver<ITenantIdResolver>(_ => new ValueTenantIdResolver(new TenantId(_tenant)));
        services.AddCQS(new[] { typeof(MultiSourceTests).Assembly }, _ => { });
        var userContext = new Mock<IUserContextProvider>();
        userContext.Setup(x => x.GetUserId()).Returns("test-user");
        services.AddSingleton(userContext.Object);
        return services;
    }

    private IServiceCollection TwoEfSources()
    {
        var services = BaseServices();
        services.AddDataAccess()
            .AddEntityFramework<TestDbContext>("A", Config(_connA), (o, _) => o.UseSqlite(_connA))
                .WithRepository<OrderAggregate, Guid>()
            .AddEntityFramework<SecondDbContext>("B", Config(_connB), (o, _) => o.UseSqlite(_connB))
                .WithRepository<ProductAggregate, Guid>()
            .AllowNonAtomicMultiSourceCommit();
        return services;
    }

    [Fact]
    public async Task Two_ef_sources_write_to_their_own_databases()
    {
        using var provider = TwoEfSources().BuildServiceProvider();
        using (var scope = provider.CreateScope())
        {
            scope.ServiceProvider.GetRequiredKeyedService<TestDbContext>("A").Database.EnsureCreated();
            scope.ServiceProvider.GetRequiredKeyedService<SecondDbContext>("B").Database.EnsureCreated();
        }

        var orderId = Guid.NewGuid();
        var productId = Guid.NewGuid();
        using (var scope = provider.CreateScope())
        {
            await scope.ServiceProvider.GetRequiredService<IMediator>().Send(new CreateOrderAndProduct(orderId, productId));
        }

        Count(_connA, "OrderAggregate", orderId).Should().Be(1);
        Count(_connB, "ProductAggregate", productId).Should().Be(1);
        Count(_connA, "ProductAggregate", productId).Should().Be(0);
        TableExists(_connB, "OrderAggregate").Should().BeFalse();
    }

    [Fact]
    public void Injecting_unkeyed_DbContext_with_two_ef_sources_throws()
    {
        using var provider = TwoEfSources().BuildServiceProvider();
        using var scope = provider.CreateScope();

        scope.ServiceProvider.GetService<DbContext>().Should().BeNull();
        scope.ServiceProvider.GetService<TestDbContext>().Should().BeNull();
        scope.ServiceProvider.GetService<EfUnitOfWork>().Should().BeNull();
    }

    [Fact]
    public void Single_ef_source_keeps_unkeyed_aliases()
    {
        var services = BaseServices();
        services.AddDataAccess()
            .AddEntityFramework<TestDbContext>("A", Config(_connA), (o, _) => o.UseSqlite(_connA))
            .WithRepository<OrderAggregate, Guid>();
        using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();

        scope.ServiceProvider.GetRequiredService<DbContext>()
            .Should().BeSameAs(scope.ServiceProvider.GetRequiredKeyedService<DbContext>("A"));
        scope.ServiceProvider.GetRequiredService<TestDbContext>()
            .Should().BeSameAs(scope.ServiceProvider.GetRequiredKeyedService<DbContext>("A"));
        provider.GetRequiredService<EfDatabaseFactory<TestDbContext>>().Should().NotBeNull();
    }

    [Fact]
    public void AddEfRepository_with_two_ef_sources_throws_with_guidance()
    {
        var services = TwoEfSources();

        FluentActions.Invoking(() => services.AddEfRepository<OrderAggregate, Guid>())
            .Should().Throw<InfrastructureException>().WithMessage("*Several Entity Framework data sources*");
    }

    [Fact]
    public void Missing_config_section_throws()
    {
        var emptyConfig = new ConfigurationBuilder().Build();

        FluentActions.Invoking(() => new ServiceCollection().AddDataAccess(emptyConfig)
                .AddEntityFramework<TestDbContext>("X", (o, conn) => o.UseSqlite(conn)))
            .Should().Throw<InfrastructureException>().WithMessage("*DataSources:X*");
    }

    [Fact]
    public void FromSection_binds_legacy_top_level_section()
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["EfDatabaseConfiguration:UseTransactions"] = "true",
            ["EfDatabaseConfiguration:Tenants:0:TenantId"] = "legacy",
            ["EfDatabaseConfiguration:Tenants:0:ConnectionString"] = "DataSource=legacy.db",
        }).Build();
        var services = new ServiceCollection();

        services.AddDataAccess(config)
            .AddEntityFramework<TestDbContext>("Primary", (o, conn) => o.UseSqlite(conn), "EfDatabaseConfiguration");

        using var provider = services.BuildServiceProvider();
        var bound = provider.GetRequiredKeyedService<EfDatabaseConfiguration>("Primary");
        bound.Tenants.Should().ContainSingle(t => t.TenantId == "legacy" && t.ConnectionString == "DataSource=legacy.db");
    }

    [Fact]
    public void DataSources_section_is_the_default()
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["DataSources:Primary:Tenants:0:TenantId"] = "t1",
            ["DataSources:Primary:Tenants:0:ConnectionString"] = "DataSource=t1.db",
        }).Build();
        var services = new ServiceCollection();

        services.AddDataAccess(config).AddEntityFramework<TestDbContext>("Primary", (o, conn) => o.UseSqlite(conn));

        using var provider = services.BuildServiceProvider();
        provider.GetRequiredKeyedService<EfDatabaseConfiguration>("Primary").Tenants.Should().ContainSingle(t => t.TenantId == "t1");
    }

    private static long Count(SqliteConnection conn, string table, Guid id)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = $"SELECT COUNT(*) FROM \"{table}\" WHERE upper(\"Id\") = upper($id)";
        cmd.Parameters.AddWithValue("$id", id.ToString());
        return (long)cmd.ExecuteScalar()!;
    }

    private static bool TableExists(SqliteConnection conn, string table)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name=$t";
        cmd.Parameters.AddWithValue("$t", table);
        return (long)cmd.ExecuteScalar()! > 0;
    }

    public void Dispose()
    {
        _connA.Dispose();
        _connB.Dispose();
    }
}
