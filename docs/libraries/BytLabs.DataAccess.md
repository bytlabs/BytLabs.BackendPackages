# BytLabs.DataAccess

Provider-agnostic persistence plumbing: unit-of-work, command-scoped transactions, and the
domain-event dispatch decorator. It defines the cross-cutting behaviors that a concrete provider
(e.g. [BytLabs.DataAccess.MongoDB](BytLabs.DataAccess.MongoDB.md)) plugs into. You normally don't
reference this directly — the MongoDB package calls it for you — but understanding it explains how
transactions and events work.

## Install

```xml
<PackageReference Include="BytLabs.DataAccess" />
```

## What's inside

| Type | Purpose |
|------|---------|
| `DatabaseConfiguration` | Base config: `UseTransactions`, `IgnoreDatabaseNamingConvention` |
| `AddDatabase<TConfig>(config)` | Registers config, `UnitOfWorkOptions`, `UnitOfWorkFactory`, and (if enabled) the transaction decorator |
| `AddDomainEventsDecorator<TAgg,TId>()` | Wraps an `IRepository<,>` so domain events publish after successful persistence |
| `CommandTransactionDecorator<,>` | MediatR pipeline behavior that runs each command in a transaction (commit on success, rollback on error; nesting-aware) |
| `DomainEventDispatcherDecorator<,>` | Repository decorator that dispatches `AggregateRootBase.DomainEvents` via MediatR after save |
| `UnitOfWorkFactory`, `UnitOfWorkOptions` | Unit-of-work creation; `UseTransactions` toggle |

## How it works

When a provider registers a repository it calls:

```csharp
services.AddDatabase(databaseConfiguration);          // UoW + (optional) transaction decorator
services.AddDomainEventsDecorator<Product, Guid>();   // events publish after persistence
```

- **Transactions** — if `DatabaseConfiguration.UseTransactions == true`, `AddDatabase` adds
  `CommandTransactionDecorator<,>` to the MediatR pipeline. Every command then runs inside a
  transaction: `BeforeRequest` → handler → `OnRequestFinished` (commit), or `OnRequestError`
  (rollback). The decorator is nesting-aware (only the outermost command owns the transaction).
- **Domain events** — `AddDomainEventsDecorator` wraps the repository with
  `DomainEventDispatcherDecorator`, which publishes each aggregate's `DomainEvents` through MediatR
  **after** the write succeeds, then clears them. This is what makes
  [`DomainEventHandler<T>`](BytLabs.Application.md) fire.

## Configuration

`DatabaseConfiguration` (and subclasses like `MongoDatabaseConfiguration`) controls behavior:

```jsonc
{
  "MongoDatabaseConfiguration": {
    "UseTransactions": false,                 // true → wrap commands in transactions (needs a replica set)
    "IgnoreDatabaseNamingConvention": false
  }
}
```

> Note: MongoDB transactions require a replica set. Keep `UseTransactions: false` for a standalone
> local Mongo.

## Multiple data sources

One service can use several stores at once — for example aggregates on Postgres and telemetry on
Cassandra — through one fluent builder. Each source has a name, its own configuration and unit of
work, and every repository is bound to exactly one source.

```csharp
services.AddDataAccess(configuration)                  // binds DataSources:{name} sections
    .AddEntityFramework<AppDbContext>("Primary",
        (o, conn) => o.UseNpgsql(conn))
        .WithRepository<Order, Guid>()
        .WithRepository<Product, Guid>()
    .AddCassandra("Telemetry")
        .WithTimeSeries<VehiclePosition, VehicleSeriesKey>(ts => ts
            .Table("vehicle_positions")
            .Bucket(TimeBucket.Day)
            .Ttl(TimeSpan.FromDays(180)));
```

- **Configuration.** Each source binds from `DataSources:{name}` by default. Pass a section name to
  bind elsewhere — `AddEntityFramework<AppDbContext>("Primary", provider, "EfDatabaseConfiguration")`
  or `AddMongo("Primary", "MongoDatabaseConfiguration")` keep an existing top-level section — or pass
  the configuration object directly. A missing section fails at registration.
- **Keyed services.** Provider infrastructure (`DbContext`, `IMongoDatabase`, Cassandra session, the
  per-source unit of work) is registered as .NET 8 keyed services, keyed by source name. The
  per-entity services stay un-keyed: `IRepository<Order, Guid>`, `IQueryable<Order>`,
  `ITimeSeriesRepository<VehiclePosition, VehicleSeriesKey>`. While a provider has a single source,
  un-keyed aliases (`DbContext`, your `TDbContext`, `IMongoDatabase`, …) are registered too, so code
  that injects them keeps working; a second source of the same provider removes them.
- **Transactions.** A source is *transactional* when it takes part in the command transaction: EF
  always, MongoDB when `UseTransactions` is true, Cassandra never. With one source, `IUnitOfWork` is
  that source's own unit of work, as before. With several, `IUnitOfWork` is a `CompositeUnitOfWork`:
  it opens and commits only the transactional source; non-transactional sources write immediately.
  **There is no cross-store atomicity**: when the transactional source rolls back, writes already
  sent to a non-transactional source (e.g. Cassandra telemetry) stay. They are idempotent, so a retry
  does not duplicate them.
- **Exactly one transactional source** by default. A service that really needs two (e.g. Postgres +
  Mongo with transactions) must call `.AllowNonAtomicMultiSourceCommit()`: they then commit one after
  the other in registration order, best-effort — if a later commit fails, the earlier one stays
  committed. A rollback then rolls back only the sources that had not committed yet, so the error
  you see is the commit failure itself. If a transaction fails to open, the ones already opened are
  rolled back and the open failure is reported.
- **Validation** (fails fast): duplicate source names, an entity bound to two sources, a missing
  configuration section, or several transactional sources without the opt-in. The last is also
  checked at host start.
- **Existing entry points keep working.** `AddEntityFrameworkDatabase<T>(cfg, provider)` registers a
  source named `EntityFrameworkDefault` and `AddMongoDatabase(cfg)` one named `MongoDefault`. An app
  that calls both keeps working as before without the opt-in; mixing either of them with a
  transactional source added through the builder still needs `.AllowNonAtomicMultiSourceCommit()`.
  `AddEfRepository` / `AddMongoRepository` bind to the single source of their kind (a repeat call
  is a no-op) and throw a clear error when there are several — use the builder then.
- **Don't mix a legacy entry point with a builder source of the same provider** (e.g.
  `AddEntityFrameworkDatabase<A>` plus `AddEntityFramework<B>("x")`): with two EF sources the
  un-keyed `DbContext` / `A` aliases are removed, so code and health checks that inject them
  un-keyed stop resolving. Move both to the builder instead.
- Health checks: builder sources get `ef:{name}`, `mongo:{name}`, `cassandra:{name}`, tagged
  `ready` (served on `/readyz` by BytLabs.Observability), not `health` (`/healthz`, liveness): a
  database outage takes the instance out of rotation instead of getting it restarted. They need no
  `Tenant` header: EF and MongoDB check every configured tenant, Cassandra queries the cluster. The legacy
  `AddEntityFrameworkDatabase` keeps its check named after the DbContext type, and the legacy
  `AddMongoDatabase` still adds no check, exactly as before.

A Cassandra source has its own settings for time limits, tenants that are not listed in
configuration, per-row expiry, range deletes and emptying a tenant: see
[BytLabs.DataAccess.Cassandra](BytLabs.DataAccess.Cassandra.md).

## Related packages
- [BytLabs.DataAccess.MongoDB](BytLabs.DataAccess.MongoDB.md) — the MongoDB provider that consumes this.
- [BytLabs.DataAccess.EntityFramework](BytLabs.DataAccess.EntityFramework.md) — the Entity Framework provider.
- [BytLabs.DataAccess.Cassandra](BytLabs.DataAccess.Cassandra.md) — Cassandra / Amazon Keyspaces time series.
- [BytLabs.Application](BytLabs.Application.md) — `IRepository`, `IUnitOfWork`, command pipeline.
