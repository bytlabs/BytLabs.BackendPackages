using BytLabs.DataAccess.EntityFramework.Test.Domain;
using Microsoft.EntityFrameworkCore;

namespace BytLabs.DataAccess.EntityFramework.Test;

/// <summary>
/// A second, independent context. It maps <see cref="ProductAggregate"/> only (a new aggregate type in
/// this assembly would be picked up by <c>TestDbContext</c>'s assembly-wide <c>IgnoreDomainEvents</c> scan).
/// </summary>
public class SecondDbContext : DbContext
{
    public SecondDbContext(DbContextOptions<SecondDbContext> options) : base(options)
    {
    }

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<ProductAggregate>(b =>
        {
            b.HasKey(x => x.Id);
            b.OwnsOne(x => x.AuditInfo);
            b.Ignore(x => x.DomainEvents);
        });

        base.OnModelCreating(modelBuilder);
    }
}
