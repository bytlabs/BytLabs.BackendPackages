# BytLabs.DataAccess.Cassandra

Time-series storage on **Apache Cassandra** or **Amazon Keyspaces** for BytLabs services, behind the
store-agnostic `ITimeSeriesRepository<TPoint, TSeriesKey>` from
[BytLabs.Application](BytLabs.Application.md). It is a data source of the
[multiple-data-sources builder](BytLabs.DataAccess.md#multiple-data-sources), so a service keeps its
aggregates on Postgres or Mongo and its telemetry on Cassandra at the same time.

## When to use

Append-mostly, high-volume readings that are read back **per series and time window**: vehicle
positions, sensor readings, meter values. Not for aggregates — there is no `IRepository` over
Cassandra, no LINQ, no GraphQL `where`/OData `$filter`. Every read needs a series key and a bounded
window, so nothing can turn into an `ALLOW FILTERING` or unbounded scan.

## Install

```xml
<PackageReference Include="BytLabs.DataAccess.Cassandra" />
```

## Usage

```csharp
// Domain
public sealed record VehicleSeriesKey(Guid VehicleId);

public sealed record VehiclePosition(Guid VehicleId, DateTimeOffset Timestamp,
    double Latitude, double Longitude, double SpeedKph, double Heading) : ITimeSeriesPoint<VehicleSeriesKey>
{
    public VehicleSeriesKey SeriesKey => new(VehicleId);
}

// Infrastructure
services.AddDataAccess(configuration)
    .AddEntityFramework<AppDbContext>("Primary", (o, conn) => o.UseNpgsql(conn))
        .WithRepository<Order, Guid>()
    .AddCassandra("Telemetry")                         // binds DataSources:Telemetry
        .WithTimeSeries<VehiclePosition, VehicleSeriesKey>(ts => ts
            .Table("vehicle_positions")
            .Bucket(TimeBucket.Day)
            .Ttl(TimeSpan.FromDays(180)));

// Application
await positions.AppendBatchAsync(batch, ct);
var page = await positions.QueryRangeAsync(new(vehicleId),
    new TimeSeriesQuery(from, to, PageSize: 500, ContinuationToken: token), ct);
var latest = await positions.LatestAsync(new(vehicleId), 1, since: null, ct);
```

## Configuration (`DataSources:{name}`)

| Setting | Default | Notes |
|---|---|---|
| `ContactPoints` | — | Host names. Keyspaces: `cassandra.<region>.amazonaws.com` |
| `Port` | `9042` | Keyspaces: `9142` |
| `LocalDatacenter` | `datacenter1` | Keyspaces: the region name, e.g. `eu-west-1` |
| `Flavor` | `Cassandra` | `Cassandra` \| `Keyspaces` (replication DDL, ACTIVE polling) |
| `KeyspacePrefix` | `""` | Keyspace per tenant: `{KeyspacePrefix}_{tenantId}` normalised |
| `Tenants[]` | — | Allow-list: `{ TenantId, Keyspace? }`. Other tenants are rejected |
| `Auth.Mode` | `None` | `None` \| `UsernamePassword` \| `AwsSigV4` (not available, see below) |
| `Auth.Username` / `Auth.Password` | — | Keyspaces: service-specific credentials |
| `Tls.Enabled`, `Tls.CaCertificatePath` | `false` | Required for Keyspaces (Amazon root CA / `sf-class2-root.crt`) |
| `Consistency` | `LocalQuorum` | Any DataStax `ConsistencyLevel` name; Keyspaces requires `LocalQuorum` for writes |
| `Schema.CreateIfMissing` | `false` | Create every tenant's keyspace + tables at host start (dev/test only) |
| `Schema.ReplicationFactor` | `1` | SimpleStrategy RF for keyspaces created on Apache Cassandra |
| `Schema.ActivePollTimeout` | `00:02:00` | How long to wait for Keyspaces DDL to become `ACTIVE` |
| `MaxBatchSize` | `30` | Statements per unlogged batch (the Keyspaces limit) |
| `MaxConcurrentWrites` | `32` | Batches in flight during `AppendBatchAsync` |

`UseTransactions` must stay `false`; `AddCassandra` throws otherwise. Use
`AddCassandra(name, "SomeOtherSection")` or `AddCassandra(name, configObject)` to bind elsewhere.

## Keyspace per tenant

Each tenant gets its own keyspace; one driver session per source serves all of them through
fully-qualified `keyspace.table` names. The current tenant comes from `ITenantIdProvider` on every
call — it is never a parameter.

Naming: `{KeyspacePrefix}_{tenantId}` is lowercased, every character outside `[a-z0-9]` becomes `_`,
runs of `_` collapse, and `t_` is prepended when the name would not start with a letter. Names over
48 characters, or two tenants mapping to the same name, fail at startup — set `Tenants[].Keyspace`
explicitly then (an explicit name must already be valid; it is not rewritten).

| Prefix | Tenant | Keyspace |
|---|---|---|
| `mstemplate` | `Test` | `mstemplate_test` |
| `mstemplate` | `default` | `mstemplate_default` |
| `telematics` | `acme-logistics` | `telematics_acme_logistics` |
| `telematics` | `Swift Freight` | `telematics_swift_freight` |
| `telematics` | `3pl--north` | `telematics_3pl_north` |
| *(empty)* | `3pl` | `t_3pl` |

Onboarding: `ICassandraSchemaManager.EnsureTenantSchemaAsync(tenantId)` creates the keyspace and every
registered table. In production prefer `GenerateCql(tenantId)` and apply the DDL out of band.
Offboarding is `DROP KEYSPACE <keyspace>`; there is no API for it.

## Physical model

```
PRIMARY KEY ((<series key columns>, bucket), ts[, <discriminator>])
WITH CLUSTERING ORDER BY (ts DESC)
```

- Series key columns are the public properties of `TSeriesKey` (snake_case); value columns are the
  other public properties of the point (`.Column(p => p.X, "name")` renames one). Supported types:
  `Guid`, `string`, `int`, `long`, `double`, `float`, `decimal`, `bool`, `DateTimeOffset`, `DateTime`,
  enums (stored as text) and their nullable forms. Anything else fails at registration.
- `bucket` is the timestamp floored to the UTC hour / day / month (`.Bucket(...)`); it bounds partition size.
- Timestamps are stored in **UTC with millisecond precision**: sub-millisecond ticks are dropped and
  the offset is normalised, so re-appending is idempotent and reads return the truncated UTC value.
- **Same series, same millisecond is last-write-wins.** When every reading in a millisecond must be
  kept, declare `.Discriminator(p => p.Sequence)`: it becomes a second clustering column. It must be
  deterministic per reading, or retries would duplicate.
- `.Ttl(...)` writes a TTL with every insert (retention).
- `AppendBatchAsync` groups points by partition and sends unlogged batches of at most `MaxBatchSize`
  per partition, at most `MaxConcurrentWrites` at a time.

## Consistency model

A Cassandra source is **never transactional**. Inside a MediatR command its writes are sent
immediately; if the command then fails and the transactional source (Postgres, Mongo with
transactions) rolls back, **the Cassandra writes stay**. Appends are idempotent upserts, so retrying
the command does not duplicate telemetry. There is no two-phase commit.

## Paging contract

`QueryRangeAsync` reads `[From, To)`, newest first by default. One call reads at most
`MaxBucketsPerPage` partitions (default 48). If it reaches that limit before the page is full it
returns what it has — **possibly an empty page** — with a continuation token. Keep calling with the
token **while `HasMore` is true**; stop when it is `false`. The token is opaque and valid only for the
query that produced it; a malformed or tampered token, or one replayed with the other `Order`, throws `ArgumentException`.

`LatestAsync(key, count, since)` searches back at most `MaxLookback` (default 30 days), or only to
`since` when that is later, and returns fewer than `count` rather than scanning further.

## Amazon Keyspaces

- `Flavor: Keyspaces`, `Port: 9142`, `LocalDatacenter: <region>`, `Tls.Enabled: true` with the Amazon
  root CA, `Consistency: LocalQuorum`.
- Authentication: **service-specific credentials** (`Auth.Mode: UsernamePassword`). `AwsSigV4` is not
  available — there is no maintained SigV4 authentication plugin for the DataStax C# driver — and
  throws `NotSupportedException` at registration.
- Keyspace and table DDL is asynchronous on Keyspaces; the schema manager polls
  `system_schema_mcs` until `ACTIVE`.
- Quotas: by default 256 keyspaces and 256 tables per Region (adjustable). Keyspace-per-tenant uses
  tenants × series-tables of them.

## Health check

`cassandra:{name}` runs `SELECT now() FROM system.local` (tags `ready`, `db`, `cassandra`): a readiness check on `/readyz`, so a Cassandra outage takes the instance out of rotation rather than getting it restarted by a liveness probe.

## Related packages
- [BytLabs.DataAccess](BytLabs.DataAccess.md) — the multiple-data-sources builder and composite unit of work.
- [BytLabs.Application](BytLabs.Application.md) — `ITimeSeriesRepository`, `TimeSeriesQuery`, `TimeSeriesPage`.
- [BytLabs.Domain](BytLabs.Domain.md) — `ITimeSeriesPoint<TSeriesKey>`.
