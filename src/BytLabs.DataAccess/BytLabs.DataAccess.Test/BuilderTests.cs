using BytLabs.DataAccess.Builder;
using BytLabs.Infrastructure.Exceptions;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;

namespace BytLabs.DataAccess.Test;

public class BuilderTests
{
    [Fact]
    public void AddDataAccess_twice_shares_one_registry()
    {
        var s = new ServiceCollection();
        s.AddDataAccess().Registry.Should().BeSameAs(s.AddDataAccess().Registry);
    }

    [Fact]
    public void Duplicate_source_name_throws()
    {
        var r = new DataSourceRegistry();
        r.AddSource(new("Primary", "EF", true));
        FluentActions.Invoking(() => r.AddSource(new("primary", "Mongo", false)))
            .Should().Throw<InfrastructureException>().WithMessage("*'primary'*already registered*");
    }

    [Fact]
    public void Entity_bound_twice_throws()
    {
        var r = new DataSourceRegistry();
        r.BindEntity(typeof(string), "A");
        FluentActions.Invoking(() => r.BindEntity(typeof(string), "B"))
            .Should().Throw<InfrastructureException>().WithMessage("*already bound to data source 'A'*");
    }

    [Fact]
    public void Two_transactional_sources_fail_validation_without_opt_in()
    {
        var r = new DataSourceRegistry();
        r.AddSource(new("Pg", "EF", true));
        r.AddSource(new("Mg", "Mongo", true));
        FluentActions.Invoking(r.Validate).Should().Throw<InfrastructureException>()
            .WithMessage("*Pg*Mg*AllowNonAtomicMultiSourceCommit*");
    }

    [Fact]
    public void Two_transactional_sources_pass_with_opt_in()
    {
        var b = new ServiceCollection().AddDataAccess();
        b.Registry.AddSource(new("Pg", "EF", true));
        b.Registry.AddSource(new("Mg", "Mongo", true));
        b.AllowNonAtomicMultiSourceCommit();
        b.Registry.Validate();
    }

    [Fact]
    public void One_transactional_plus_non_transactional_passes()
    {
        var r = new DataSourceRegistry();
        r.AddSource(new("Pg", "EF", true));
        r.AddSource(new("Cass", "Cassandra", false));
        r.Validate();
    }
}
