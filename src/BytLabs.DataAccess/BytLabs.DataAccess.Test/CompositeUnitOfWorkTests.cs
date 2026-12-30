using BytLabs.Application.DataAccess;
using BytLabs.DataAccess.Builder;
using BytLabs.DataAccess.Decorators;
using BytLabs.DataAccess.UnitOfWork;
using BytLabs.Infrastructure.Exceptions;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Moq;

namespace BytLabs.DataAccess.Test;

public class CompositeUnitOfWorkTests
{
    private static Mock<IDataSourceUnitOfWork> Part(string name, bool tx, MockBehavior behavior = MockBehavior.Loose)
    {
        var m = new Mock<IDataSourceUnitOfWork>(behavior);
        m.SetupGet(x => x.DataSourceName).Returns(name);
        m.SetupGet(x => x.IsTransactional).Returns(tx);
        m.Setup(x => x.OpenTransactionAsync()).Returns(Task.CompletedTask);
        m.Setup(x => x.CommitAsync()).Returns(Task.CompletedTask);
        m.Setup(x => x.RollbackAsync()).Returns(Task.CompletedTask);
        return m;
    }

    private static DataSourceRegistry Registry(bool optIn, params (string Name, bool Tx)[] sources)
    {
        var b = new ServiceCollection().AddDataAccess();
        foreach (var (name, tx) in sources)
            b.Registry.AddSource(new(name, "Test", tx));
        if (optIn) b.AllowNonAtomicMultiSourceCommit();
        return b.Registry;
    }

    [Fact]
    public async Task Open_opens_only_transactional_parts()
    {
        var pg = Part("pg", true);
        var cass = Part("cass", false);
        var uow = new CompositeUnitOfWork([pg.Object, cass.Object], Registry(false, ("pg", true), ("cass", false)));

        await uow.OpenTransactionAsync();

        pg.Verify(x => x.OpenTransactionAsync(), Times.Once);
        cass.Verify(x => x.OpenTransactionAsync(), Times.Never);
    }

    [Fact]
    public async Task Commit_commits_transactional_parts_in_registration_order()
    {
        var calls = new List<string>();
        var pg = Part("pg", true);
        pg.Setup(x => x.CommitAsync()).Callback(() => calls.Add("pg")).Returns(Task.CompletedTask);
        var cass = Part("cass", false);
        var mongo = Part("mongo", true);
        mongo.Setup(x => x.CommitAsync()).Callback(() => calls.Add("mongo")).Returns(Task.CompletedTask);
        var uow = new CompositeUnitOfWork([pg.Object, cass.Object, mongo.Object],
            Registry(true, ("pg", true), ("cass", false), ("mongo", true)));

        await uow.OpenTransactionAsync();
        await uow.CommitAsync();

        calls.Should().Equal("pg", "mongo");
        cass.Verify(x => x.CommitAsync(), Times.Never);
    }

    [Fact]
    public async Task Rollback_attempts_every_transactional_part_and_rethrows_first_error()
    {
        var pg = Part("pg", true);
        pg.Setup(x => x.RollbackAsync()).ThrowsAsync(new InvalidOperationException("pg"));
        var mongo = Part("mongo", true);
        var cass = Part("cass", false);
        var uow = new CompositeUnitOfWork([pg.Object, mongo.Object, cass.Object],
            Registry(true, ("pg", true), ("mongo", true), ("cass", false)));

        await uow.OpenTransactionAsync();
        var act = () => uow.RollbackAsync();

        (await act.Should().ThrowAsync<InvalidOperationException>()).WithMessage("pg");
        mongo.Verify(x => x.RollbackAsync(), Times.Once);
        cass.Verify(x => x.RollbackAsync(), Times.Never);
    }

    [Fact]
    public void Constructor_validates_registry()
    {
        var act = () => new CompositeUnitOfWork([Part("pg", true).Object, Part("mongo", true).Object],
            Registry(false, ("pg", true), ("mongo", true)));

        act.Should().Throw<InfrastructureException>();
    }

    [Fact]
    public void Dispose_disposes_every_part()
    {
        var pg = Part("pg", true);
        var cass = Part("cass", false);
        new CompositeUnitOfWork([pg.Object, cass.Object], Registry(false, ("pg", true), ("cass", false))).Dispose();

        pg.Verify(x => x.Dispose(), Times.Once);
        cass.Verify(x => x.Dispose(), Times.Once);
    }

    [Fact]
    public void RegisterDataSourceCore_with_only_non_transactional_source_adds_no_transaction_decorator()
    {
        var services = new ServiceCollection();
        services.AddDataAccess().RegisterDataSourceCore(new("cass", "Cassandra", false), new DatabaseConfiguration { UseTransactions = false });

        services.Any(d => !d.IsKeyedService && d.ImplementationType == typeof(CommandTransactionDecorator<,>)).Should().BeFalse();
        services.Any(d => !d.IsKeyedService && d.ServiceType == typeof(IUnitOfWork)).Should().BeTrue();
    }

    [Fact]
    public void IUnitOfWork_is_the_source_unit_of_work_with_one_source_and_the_composite_with_several()
    {
        var single = new ServiceCollection();
        var part = Part("pg", true).Object;
        single.AddKeyedScoped<IDataSourceUnitOfWork>("pg", (_, _) => part);
        single.AddDataAccess().RegisterDataSourceCore(new("pg", "EF", true), new DatabaseConfiguration());
        using (var sp = single.BuildServiceProvider())
        using (var scope = sp.CreateScope())
            scope.ServiceProvider.GetRequiredService<IUnitOfWork>().Should().BeSameAs(part);

        var several = new ServiceCollection();
        several.AddScoped<IDataSourceUnitOfWork>(_ => Part("pg", true).Object);
        several.AddScoped<IDataSourceUnitOfWork>(_ => Part("cass", false).Object);
        var b = several.AddDataAccess();
        b.RegisterDataSourceCore(new("pg", "EF", true), new DatabaseConfiguration());
        b.RegisterDataSourceCore(new("cass", "Cassandra", false), new DatabaseConfiguration { UseTransactions = false });
        using (var sp = several.BuildServiceProvider())
        using (var scope = sp.CreateScope())
            scope.ServiceProvider.GetRequiredService<IUnitOfWork>().Should().BeOfType<CompositeUnitOfWork>();
    }

    [Fact]
    public void RegisterDataSourceCore_with_transactional_source_adds_the_decorator_once()
    {
        var services = new ServiceCollection();
        var b = services.AddDataAccess().AllowNonAtomicMultiSourceCommit();
        b.RegisterDataSourceCore(new("a", "EF", true), new DatabaseConfiguration());
        b.RegisterDataSourceCore(new("b", "EF", true), new DatabaseConfiguration());

        services.Count(d => !d.IsKeyedService && d.ImplementationType == typeof(CommandTransactionDecorator<,>)).Should().Be(1);
    }

    [Fact]
    public async Task Rollback_after_a_partial_commit_skips_parts_that_already_committed()
    {
        var pg = Part("pg", true);
        var mongo = Part("mongo", true);
        mongo.Setup(x => x.CommitAsync()).ThrowsAsync(new InvalidOperationException("write conflict"));
        var uow = new CompositeUnitOfWork([pg.Object, mongo.Object], Registry(true, ("pg", true), ("mongo", true)));

        await uow.OpenTransactionAsync();
        await FluentActions.Awaiting(uow.CommitAsync).Should().ThrowAsync<InvalidOperationException>().WithMessage("write conflict");
        await uow.RollbackAsync();

        pg.Verify(x => x.RollbackAsync(), Times.Never);
        mongo.Verify(x => x.RollbackAsync(), Times.Once);
    }

    [Fact]
    public async Task Failed_open_rolls_back_parts_already_opened_and_surfaces_the_open_error()
    {
        var pg = Part("pg", true);
        var mongo = Part("mongo", true);
        mongo.Setup(x => x.OpenTransactionAsync()).ThrowsAsync(new TimeoutException("mongo down"));
        var uow = new CompositeUnitOfWork([pg.Object, mongo.Object], Registry(true, ("pg", true), ("mongo", true)));

        await FluentActions.Awaiting(uow.OpenTransactionAsync).Should().ThrowAsync<TimeoutException>().WithMessage("mongo down");

        pg.Verify(x => x.RollbackAsync(), Times.Once);
        mongo.Verify(x => x.RollbackAsync(), Times.Never);
    }

    [Fact]
    public async Task Manager_error_after_a_failed_open_does_not_hide_the_failure()
    {
        var uow = new Mock<IUnitOfWork>();
        uow.Setup(x => x.OpenTransactionAsync()).ThrowsAsync(new TimeoutException("down"));
        var manager = new CommandTransactionManager(
            Microsoft.Extensions.Logging.Abstractions.NullLogger<CommandTransactionManager>.Instance, uow.Object);
        var command = new Mock<BytLabs.Application.CQS.Commands.ICommandBase>().Object;

        await FluentActions.Awaiting(() => manager.BeforeRequest(command)).Should().ThrowAsync<TimeoutException>();
        await FluentActions.Awaiting(() => manager.OnRequestError(command, new TimeoutException("down"))).Should().NotThrowAsync();
        uow.Verify(x => x.RollbackAsync(), Times.Never);
    }
}
