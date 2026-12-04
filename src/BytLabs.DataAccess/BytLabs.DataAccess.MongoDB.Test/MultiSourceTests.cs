using BytLabs.Application;
using BytLabs.Application.DataAccess;
using BytLabs.Application.UserContext;
using BytLabs.DataAccess.MongoDB.Configuration;
using BytLabs.Multitenancy;
using BytLabs.Multitenancy.Resolvers;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using MongoDB.Bson;
using MongoDB.Driver;
using Moq;
using Testcontainers.MongoDb;

namespace BytLabs.DataAccess.MongoDB.Test;

/// <summary>Starts a throw-away standalone MongoDB (no replica set: these sources run without transactions).</summary>
public sealed class MongoContainerFixture : IAsyncLifetime
{
    private readonly MongoDbContainer _container = new MongoDbBuilder().WithImage("mongo:7.0").Build();

    public string ConnectionString => _container.GetConnectionString();

    public Task InitializeAsync() => _container.StartAsync();

    public Task DisposeAsync() => _container.DisposeAsync().AsTask();
}

public class MultiSourceTests : IClassFixture<MongoContainerFixture>
{
    private readonly MongoContainerFixture _mongo;

    public MultiSourceTests(MongoContainerFixture mongo) => _mongo = mongo;

    private static IServiceCollection BaseServices(string tenant)
    {
        var services = new ServiceCollection();
        services.AddFakeLogging();
        services.AddMultitenancy()
            .AddResolver<ITenantIdResolver>(_ => new ValueTenantIdResolver(new TenantId(tenant)));
        services.AddCQS([typeof(MultiSourceTests).Assembly], _ => { });
        var userContext = new Mock<IUserContextProvider>();
        userContext.Setup(x => x.GetUserId()).Returns("test-user");
        services.AddSingleton(userContext.Object);
        return services;
    }

    [Fact]
    public void Mongo_with_UseTransactions_false_registers_no_transaction_decorator()
    {
        var services = BaseServices("bytlabs");
        services.AddMongoDatabase(new MongoDatabaseConfiguration
        {
            ConnectionString = "mongodb://localhost:27017",
            DatabaseName = "test",
            UseTransactions = false
        });

        services.Any(d => !d.IsKeyedService && d.ImplementationType?.Name == "CommandTransactionDecorator`2").Should().BeFalse();
        using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();
        scope.ServiceProvider.GetRequiredService<IUnitOfWork>().Should().BeOfType<MongoUnitOfWork>();
        scope.ServiceProvider.GetRequiredService<IMongoDatabase>().Should().NotBeNull();
    }

    [Fact]
    public void Mongo_without_transactions_plus_ef_passes_validation()
    {
        var b = BaseServices("bytlabs").AddDataAccess();
        b.RegisterDataSourceCore(new("P", "EntityFramework", true), new DatabaseConfiguration());
        b.AddMongo("M", new MongoDatabaseConfiguration
        {
            ConnectionString = "mongodb://localhost:27017",
            DatabaseName = "m",
            UseTransactions = false
        });

        b.Registry.Validate();
        b.Registry.Sources.Single(s => s.Name == "M").IsTransactional.Should().BeFalse();
    }

    [Fact]
    public async Task Two_mongo_sources_use_their_own_databases()
    {
        var tenant = "t" + Guid.NewGuid().ToString("N")[..8];
        var services = BaseServices(tenant);
        services.AddDataAccess()
            .AddMongo("A", new MongoDatabaseConfiguration { ConnectionString = _mongo.ConnectionString, DatabaseName = "a-db", UseTransactions = false })
                .WithRepository<OrderAggregate, Guid>()
            .AddMongo("B", new MongoDatabaseConfiguration { ConnectionString = _mongo.ConnectionString, DatabaseName = "b-db", UseTransactions = false })
                .WithRepository<ShipmentAggregate, Guid>();

        using var provider = services.BuildServiceProvider();
        var orderId = Guid.NewGuid();
        var productId = Guid.NewGuid();
        using (var scope = provider.CreateScope())
        {
            await scope.ServiceProvider.GetRequiredService<IRepository<OrderAggregate, Guid>>()
                .InsertAsync(new OrderAggregate(orderId, "Ann", 5m), CancellationToken.None);
            await scope.ServiceProvider.GetRequiredService<IRepository<ShipmentAggregate, Guid>>()
                .InsertAsync(new ShipmentAggregate(productId, "DHL"), CancellationToken.None);
            scope.ServiceProvider.GetService<IMongoDatabase>().Should().BeNull("two Mongo sources make un-keyed injection ambiguous");
        }

        var client = new MongoClient(_mongo.ConnectionString);
        var dbA = client.GetDatabase($"a-db-{tenant}");
        var dbB = client.GetDatabase($"b-db-{tenant}");
        (await dbA.ListCollectionNames().ToListAsync()).Should().Contain(MongoDatabaseHelper.CreateCollectionName<OrderAggregate>())
            .And.NotContain(MongoDatabaseHelper.CreateCollectionName<ShipmentAggregate>());
        (await dbB.ListCollectionNames().ToListAsync()).Should().Contain(MongoDatabaseHelper.CreateCollectionName<ShipmentAggregate>())
            .And.NotContain(MongoDatabaseHelper.CreateCollectionName<OrderAggregate>());
    }

    [Fact]
    public void Factory_uses_its_own_naming_setting_not_the_first_registered_DatabaseConfiguration()
    {
        var services = BaseServices("MixedCase");
        var b = services.AddDataAccess();
        b.RegisterDataSourceCore(new("P", "EntityFramework", true), new DatabaseConfiguration { IgnoreDatabaseNamingConvention = false });
        b.AddMongo("M", new MongoDatabaseConfiguration
        {
            ConnectionString = "mongodb://localhost:27017",
            DatabaseName = "MyDb",
            IgnoreDatabaseNamingConvention = true,
            UseTransactions = false
        });

        using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();
        scope.ServiceProvider.GetRequiredKeyedService<IMongoDatabase>("M").DatabaseNamespace.DatabaseName
            .Should().Be("MyDb-MixedCase");
    }
}

public class ShipmentAggregate : BytLabs.Domain.Entities.AggregateRootBase<Guid>
{
    public ShipmentAggregate(Guid id, string carrier) : base(id) => Carrier = carrier;

    public string Carrier { get; private set; }
}
