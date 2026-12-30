---
name: bytlabs-data-access
description: Use when persisting data in a BytLabs service - registering repositories, choosing MongoDB, Entity Framework or Cassandra, using several data sources at once (AddDataAccess builder), time-series data on Cassandra / Amazon Keyspaces (ITimeSeriesRepository), IRepository/IUnitOfWork, transactions, domain-event dispatch, per-tenant databases, and dynamic-data queries.
---

# BytLabs data access

## Choosing a provider

| | `BytLabs.DataAccess.MongoDB` | `BytLabs.DataAccess.EntityFramework` | `BytLabs.DataAccess.Cassandra` |
|---|---|---|---|
| Holds | Aggregates (default) | Aggregates (alternative) | **Time series only** — never aggregates |
| Abstraction | `IRepository<,>` | `IRepository<,>` + `IQueryable<T>` | `ITimeSeriesRepository<TPoint, TSeriesKey>` |
| Tenancy | Database per tenant, `"{DatabaseName}-{tenantId}"` | Explicit `Tenants` of `{ TenantId, ConnectionString }` | Keyspace per tenant, `{KeyspacePrefix}_{tenantId}`; listed `Tenants` only, unless `AllowUnlistedTenants` |
| You supply | Connection string + database name | Your own `DbContext` **and** a provider delegate | Contact points, datacenter, keyspace prefix |
| Transactional | Only with `UseTransactions` (replica set) | Always | Never |
| Dynamic data | Sorting only (see below) | Sorting only | — |

Aggregates live on **one** of MongoDB or EF. A service may add more sources next to it — most
often Cassandra for telemetry — through the multiple-data-sources builder below (5.4.0+).

## Provider-agnostic core (`BytLabs.DataAccess`)

| Type | Purpose |
|------|---------|
| `DatabaseConfiguration` | Base config: `UseTransactions`, `IgnoreDatabaseNamingConvention` |
| `AddDatabase<TConfig>(config)` | Registers config, `UnitOfWorkOptions`, `UnitOfWorkFactory`, and (if enabled) the transaction decorator |
| `AddDomainEventsDecorator<TAgg,TId>()` | Wraps an `IRepository<,>` so domain events publish after successful persistence |
| `CommandTransactionDecorator<,>` | MediatR behavior running each command in a transaction (commit on success, rollback on error; nesting-aware) |
| `DomainEventDispatcherDecorator<,>` | Repository decorator dispatching `DomainEvents` via MediatR after save |
| `UnitOfWorkFactory`, `UnitOfWorkOptions` | Unit-of-work creation; `UseTransactions` toggle |

The provider packages contribute only provider-specific pieces plus DI wiring.

## MongoDB registration

```csharp
services.AddMongoDatabase(config.GetConfiguration<MongoDatabaseConfiguration>())
    .AddMongoRepository<Product, Guid>();
```

| Member | Notes |
|---|---|
| `AddMongoDatabase(config)` | Conventions, base class maps, `JsonElement` serializer, `IMongoClient`, per-tenant `IMongoDatabase`, `IUnitOfWork`, health checks |
| `AddMongoRepository<TEntity,TIdentity>(collectionName?, autoMap?, configureEntity?)` | Registers `IRepository<,>` (`MongoRepository`), the collection, and the domain-event decorator |
| `MongoDatabaseConfiguration` | `DatabaseName`, `ConnectionString` (+ inherited `UseTransactions`, `IgnoreDatabaseNamingConvention`) |
| `IMongoDatabase.GetCollection<TAggregate>()` | Collection by conventional name |
| `MongoDatabaseFactory`, `MongoDatabaseHelper` | `GetDatabaseNameForTenant`, `CreateCollectionName` |
| `JsonElementSerializer`, `MongoDbConventions` | Store `JsonElement` natively; camelCase naming |

## Entity Framework registration

```csharp
services.AddEntityFrameworkDatabase<AppDbContext>(efConfig,
        (options, connectionString) => options.UseNpgsql(connectionString))
    .AddEfRepository<Order, Guid>()
    .AddEfRepository<Product, Guid>();
```

- `EfDatabaseConfiguration.Tenants` is a `List<EfTenantConfiguration>` of
  `{ TenantId, ConnectionString }`. `EfDatabaseFactory<TDbContext>` resolves and caches the
  `DbContext` for the current tenant.
- The package is provider-agnostic, so **you** pass the provider delegate
  (`UseNpgsql`, `UseSqlServer`, …).
- `AddEfRepository<TEntity,TId>()` registers the write-side `IRepository<,>` **and** a
  no-tracking read-side `IQueryable<TEntity>`.
- `modelBuilder.IgnoreDomainEvents(assemblies)` **must** be called in `OnModelCreating`, or EF
  tries to map the `DomainEvents` property and the model build fails.
- `IQueryable<T>.IncludeAggregateEntities(context)` eager-loads an aggregate's navigations.

## Multiple data sources (5.4.0+)

One fluent builder registers every source by name; each repository binds to exactly one source.

```csharp
services.AddDataAccess(configuration)                       // binds DataSources:{name}
    .AddEntityFramework<AppDbContext>("Primary", (o, conn) => o.UseNpgsql(conn))
        .WithRepository<Order, Guid>()
        .WithRepository<Product, Guid>()
    .AddCassandra("Telemetry")
        .WithTimeSeries<VehiclePosition, VehicleSeriesKey>(ts => ts
            .Table("vehicle_positions")
            .Bucket(TimeBucket.Day)
            .Ttl(TimeSpan.FromDays(180)));
```

- Sources: `AddEntityFramework<TDbContext>(name, provider[, section])`, `AddMongo(name[, section])`,
  `AddCassandra(name[, section])`; each also accepts a configuration object instead of a section.
  Default section is `DataSources:{name}`; a missing section fails at registration.
- Handlers still inject un-keyed `IRepository<Order, Guid>`, `IQueryable<Order>` and
  `ITimeSeriesRepository<VehiclePosition, VehicleSeriesKey>`. Provider infrastructure (`DbContext`,
  `IMongoDatabase`, Cassandra session, unit of work) is keyed by source name.
- **Exactly one transactional source** (EF, or Mongo with `UseTransactions`). Two need
  `.AllowNonAtomicMultiSourceCommit()` — they then commit one after the other, best-effort.
- **No cross-store atomicity.** Cassandra writes are sent immediately; if the command later fails
  and the transactional source rolls back, the telemetry stays. Appends are idempotent upserts, so
  a retry does not duplicate. Never promise "all or nothing" across stores.
- Fails fast on: duplicate source names, an entity bound to two sources, a missing section, two
  transactional sources without the opt-in.
- `AddMongoDatabase` / `AddEntityFrameworkDatabase` still work (sources `MongoDefault` /
  `EntityFrameworkDefault`). Do not mix a legacy entry point with a builder source **of the same
  provider** — move both to the builder.
- Health checks `ef:{name}`, `mongo:{name}`, `cassandra:{name}` are tagged `ready` (served on
  `/readyz`), never liveness, and need no `Tenant` header (EF and Mongo probe every configured tenant,
  Cassandra queries the cluster). A Cassandra outage makes `/readyz` unhealthy on every instance: do not
  route all traffic by it if the service must work without Cassandra.

## Time series on Cassandra / Amazon Keyspaces

For append-mostly readings read back **per series and time window** (positions, sensor values).
No LINQ, no GraphQL `where`, no OData `$filter`: every read needs a series key and a bounded window.

```csharp
// Domain (BytLabs.Domain)
public sealed record VehicleSeriesKey(Guid VehicleId);
public sealed record VehiclePosition(Guid VehicleId, DateTimeOffset Timestamp,
    double Latitude, double Longitude) : ITimeSeriesPoint<VehicleSeriesKey>
{
    public VehicleSeriesKey SeriesKey => new(VehicleId);
}

// Application — ITimeSeriesRepository<VehiclePosition, VehicleSeriesKey> positions
await positions.AppendBatchAsync(batch, ct);
var page = await positions.QueryRangeAsync(new(vehicleId),
    new TimeSeriesQuery(from, to, PageSize: 500, ContinuationToken: token), ct);
var latest = await positions.LatestAsync(new(vehicleId), 1, since: null, ct);
```

`ITimeSeriesRepository<TPoint, TSeriesKey>` in full:

```csharp
Task AppendAsync(TPoint point, CancellationToken ct);
Task AppendAsync(TPoint point, DateTimeOffset? expiresAt, CancellationToken ct);
Task AppendBatchAsync(IReadOnlyCollection<TPoint> points, CancellationToken ct);
Task AppendBatchAsync(IReadOnlyCollection<TPoint> points, Func<TPoint, DateTimeOffset?> expiresAt, CancellationToken ct);
Task<TimeSeriesPage<TPoint>> QueryRangeAsync(TSeriesKey key, TimeSeriesQuery query, CancellationToken ct);
Task<IReadOnlyList<TPoint>> LatestAsync(TSeriesKey key, int count, DateTimeOffset? since, CancellationToken ct);
Task DeleteRangeAsync(TSeriesKey key, DateTimeOffset from, DateTimeOffset to, CancellationToken ct);
```

- Table: `PRIMARY KEY ((series key columns, bucket), ts)`, newest first. `.Bucket(Hour|Day|Month)`
  bounds partition size; `.Ttl(...)` sets retention; `.Discriminator(p => p.Seq)` keeps several
  readings in the same millisecond (otherwise last write wins); `.Column(p => p.X, "name")` renames.
  `byte[]` works for value columns only.
- **Expiry per row:** `null` = the series' `.Ttl(...)`, if any; now or past = not written (a stored copy
  stays). Capped at 20 years; a default `cassandra:5` refuses an expiry past 2038-01-19.
- `.LeaveNullsUnset()` skips `null` values (no tombstone). **Unsafe** where a different reading can
  overwrite a row (same key, millisecond, discriminator): the old value stays.
- **Deleting:** `[from, to)`, no undo, not atomic (calling again is safe). Done in pieces of
  `MaxRowsPerDelete` (1,000; Keyspaces refuses more per range delete). Keyspaces deletes in the
  background, so rows can still be read for a moment; more than 1,000 rows in one millisecond cannot be
  deleted there. Every bucket in the window is read, also empty ones: keep the window close to the data.
- Timestamps are stored UTC, millisecond precision.
- **Paging:** keep calling with `page.ContinuationToken` while it is non-null — a page can be
  **empty** and still have more. Tokens are opaque and tied to their query; a bad one or one
  replayed with the other order throws `ArgumentException` (map it to a 400).
- `LatestAsync` looks back at most `MaxLookback` (30 days by default) and leaves out points dated after now.
- Config `DataSources:{name}`: `ContactPoints`, `Port`, `LocalDatacenter`, `KeyspacePrefix`,
  `Tenants[]`, `Flavor` (`Cassandra` | `Keyspaces`), `Auth`, `Tls`, `Consistency`, `MaxBatchSize` (30),
  `MaxConcurrentWrites` (32), `MaxRowsPerDelete` (1000).
- **Time limits:** `ConnectTimeout` 2 s (per server), `ReconnectDelay` 10 s, `RequestTimeout` 5 s **per
  request**: each batch sent, each partition read, each delete statement, not each `AppendBatchAsync`,
  `QueryRangeAsync` or `DeleteRangeAsync` call. The `CancellationToken` limits the whole call. The source
  starts connecting at host start without blocking or failing it, except with `Schema.CreateIfMissing`:
  then the start waits for the schema and can fail.
- **Exceptions:** `DataSourceUnavailableException` (an `InfrastructureException`) when the server cannot be
  reached or no connection is there in time; `TimeoutException` when a connected request runs out of time.
- **A cancelled or timed-out append or delete may still take effect later.** Do not treat it as "not
  stored"; send the same one again.
- **Schema settings:** `Schema.CreateIfMissing` (listed tenants at host start, dev/test only),
  `Schema.CreateOnFirstUse` (`false`; **never in production**, any tenant key would make a keyspace),
  `Schema.ReplicationFactor` 1, `Schema.ConnectionWait` 30 s, `Schema.ActivePollTimeout` 2 min.
- **`AllowUnlistedTenants`** (`false`): needs a `KeyspacePrefix` of 1 to 24 characters; the keyspace is
  `CassandraKeyspaceNaming.ForUnlisted(prefix, tenantId)`. Listing a tenant that already has data needs
  `Keyspace` set to that name. On a shared cluster no prefix may start with another's followed by `_`.
- **Schema manager** (`ICassandraSchemaManager`): `GenerateCql(tenantId)` (creates only, no `ALTER`),
  `EnsureTenantSchemaAsync(tenantId, ct)`, `EnsureAllTenantsAsync(ct)`, `ClearTenantAsync(tenantId, ct)`.
  Ensure adds new value columns, never changes a type, and throws on a removed or added key column.
- **`ClearTenantAsync` has no undo.** Pass known ids only: with `AllowUnlistedTenants` a mistyped id makes a
  new, empty keyspace. Cassandra truncates (`auto_snapshot` keeps a copy on disk);
  Keyspaces drops and recreates each table, losing hand-set table settings and columns the type no
  longer has. A table that conflicts with its type cannot be cleared. After a failure wait a moment,
  then call it again.
- **Amazon Keyspaces:** `Flavor: Keyspaces`, port `9142`, `LocalDatacenter` = region, TLS on (no CA file),
  `Consistency: LocalQuorum`, `Auth.Mode: UsernamePassword` with service-specific credentials.
  `AwsSigV4` is **not** supported (throws). Default quotas 256 keyspaces and **256 tables** per region;
  each tenant spends one keyspace and one table per series.
- **TTL on Keyspaces** works only on a table with TTL switched on. The package does that for tables it
  creates; a table made without it keeps it off and TTL writes are refused.
- `UseTransactions` must stay `false` on a Cassandra source (`AddCassandra` throws otherwise).

## Spelling — these are the real identifiers

Two of these are misspelled in the source, and the soft-delete one **differs between providers**.
Copy them exactly; "correcting" them produces code that does not compile.

| Provider | Soft delete | Dynamic-data sort |
|---|---|---|
| MongoDB (`IAggregateFluent<T>`) | `ExcludeSoftDeletedEntites()` — no second `i` | `AppySortingWithDynamicData(order)` — no `l` |
| Entity Framework (`IQueryable<T>`) | `ExcludeSoftDeletedEntities()` — correctly spelled | `AppySortingWithDynamicData(order)` — no `l` |

```csharp
db.GetCollection<Product>()
  .Aggregate()
  .ExcludeSoftDeletedEntites()
  .AppySortingWithDynamicData(order)
  .Project(Builders<Product>.Projection.As<ProductDto>())
  .AsExecutable();
```

**Dynamic-data filtering is not implemented in either provider.** The filter input types
(`InputFilteringDynamicData`, `DataOperationFilter`, `FilterOperation`, `ValueKind`) live in
`BytLabs.Application` and are exposed through GraphQL, but no translation layer consumes them.
Only sorting is wired up. Do not call a `FilterData`, `FilterDataField`, or
`ApplyDynamicDataFilteration` method — they do not exist.

## One repository per aggregate root

Registration is explicit and per-aggregate. A missing `AddMongoRepository<,>` /
`AddEfRepository<,>` / builder `.WithRepository<,>()` is a **runtime** DI resolution failure, not a compile error — the most common
symptom is a handler that will not construct. Never register a repository for a non-aggregate
entity; sub-entities are reached through their aggregate root.

## Transactions and domain events

With `UseTransactions` enabled, each command runs in a transaction that commits on success and
rolls back on error, nesting-aware. Domain events dispatch through MediatR only after a
successful save, via the decorator that `AddMongoRepository`/`AddEfRepository` installs.

Handlers should manage neither. If domain events never fire, the usual cause is a repository
registered without going through those helpers.

## Multitenancy is automatic

The tenant comes from `ITenantIdProvider`; the data layer selects the database (or the Cassandra
keyspace). **Never pass a tenant id into a repository call, a command, or a query.** See `bytlabs-cross-cutting`.

For any signature not shown here, use `bytlabs-api-lookup` — do not guess.
