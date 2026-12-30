using BytLabs.Domain.Entities;
using Microsoft.EntityFrameworkCore;

namespace BytLabs.DataAccess.Cassandra.Test.Model;

public class DeviceAggregate : AggregateRootBase<Guid>
{
    public DeviceAggregate(Guid id, string name) : base(id) => Name = name;

    public string Name { get; private set; }
}

public class SqliteDbContext(DbContextOptions<SqliteDbContext> options) : DbContext(options)
{
    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<DeviceAggregate>(b =>
        {
            b.HasKey(x => x.Id);
            b.OwnsOne(x => x.AuditInfo);
            b.Ignore(x => x.DomainEvents);
        });
    }
}
