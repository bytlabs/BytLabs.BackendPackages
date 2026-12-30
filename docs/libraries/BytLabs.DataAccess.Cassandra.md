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

// A row with its own expiry, and a delete of [from, to)
await positions.AppendAsync(position, expiresAt: position.Timestamp.AddDays(30), ct);
await positions.DeleteRangeAsync(new(vehicleId), from, to, ct);
```

## Configuration (`DataSources:{name}`)

| Setting | Default | Notes |
|---|---|---|
| `ContactPoints` | — | Host names. Keyspaces: `cassandra.<region>.amazonaws.com` |
| `Port` | `9042` | Keyspaces: `9142` |
| `LocalDatacenter` | `datacenter1` | Keyspaces: the region name, e.g. `eu-west-1` |
| `Flavor` | `Cassandra` | `Cassandra` \| `Keyspaces` (replication DDL, ACTIVE polling) |
| `KeyspacePrefix` | `""` | Keyspace per tenant: `{KeyspacePrefix}_{tenantId}` normalised |
| `Tenants[]` | — | `{ TenantId, Keyspace? }`. The only tenants the source takes, unless `AllowUnlistedTenants` is set |
| `AllowUnlistedTenants` | `false` | Also take tenants that are not listed (see [Unlisted tenants](#unlisted-tenants)). Needs a `KeyspacePrefix` of 1 to 24 characters |
| `Auth.Mode` | `None` | `None` \| `UsernamePassword` \| `AwsSigV4` (not available, see below) |
| `Auth.Username` / `Auth.Password` | — | Keyspaces: service-specific credentials |
| `Tls.Enabled` | `false` | Required for Keyspaces |
| `Tls.CaCertificatePath` | `null` | `null` uses the operating system's trust store, which is right for Keyspaces. Set it to a CA file (PEM or DER) when the server's certificate comes from a CA of your own: that CA is then trusted too |
| `Consistency` | `LocalQuorum` | Any DataStax `ConsistencyLevel` name; Keyspaces requires `LocalQuorum` for writes |
| `ConnectTimeout` | `00:00:02` | How long to try one server when connecting. A host name can stand for several servers |
| `RequestTimeout` | `00:00:05` | The most one request may take (see [Time limits and connecting](#time-limits-and-connecting)) |
| `ReconnectDelay` | `00:00:10` | How long calls fail at once after a failed connect; also the longest pause between the driver's reconnect attempts |
| `Schema.CreateIfMissing` | `false` | Create every listed tenant's keyspace + tables at host start (dev/test only) |
| `Schema.CreateOnFirstUse` | `false` | Create a tenant's keyspace + tables the first time a repository is used for it. Dev/test only, **never in production** |
| `Schema.ReplicationFactor` | `1` | SimpleStrategy RF for keyspaces created on Apache Cassandra |
| `Schema.ConnectionWait` | `00:00:30` | How long schema work waits for the connection, in place of `RequestTimeout` |
| `Schema.ActivePollTimeout` | `00:02:00` | How long schema work waits for a statement to be answered, for a busy Keyspaces to take it, and for the change to be ready: each on its own |
| `MaxBatchSize` | `30` | Statements per unlogged batch (the Keyspaces limit) |
| `MaxConcurrentWrites` | `32` | Batches in flight during `AppendBatchAsync` |
| `MaxRowsPerDelete` | `1000` | Rows one delete statement of `DeleteRangeAsync` takes, at least 1. Keyspaces refuses more than 1,000 |

`UseTransactions` must stay `false`; `AddCassandra` throws otherwise. Use
`AddCassandra(name, "SomeOtherSection")` or `AddCassandra(name, configObject)` to bind elsewhere.
The time limits must be more than zero and at most 24 days.

## Time limits and connecting

The source starts connecting when the host starts. The start does not wait for it and does not fail
with it: a warning is logged and a later call tries again. (`Schema.CreateIfMissing` is different: it
makes the schema during the start, so the start waits and can fail.) Calls made at the same time share
one connect. After a failed connect, calls fail at once for `ReconnectDelay`.

`RequestTimeout` holds **per request**, not per call: one append, one batch of `AppendBatchAsync`, one
partition read of `QueryRangeAsync` or `LatestAsync`, one statement of `DeleteRangeAsync`. It covers
connecting, preparing, the request and new tries while the server is busy. A call that sends many
requests can take much longer; its `CancellationToken` limits the whole call.

Besides mistakes in the call or the setup, every repository call can throw:

| Exception | When |
|---|---|
| `DataSourceUnavailableException` (an `InfrastructureException`) | The server cannot be reached, or there was no connection in time |
| `TimeoutException` | Connected, but the request ran out of time. When the server was too busy, its own error is the inner exception |

**A write that was given up can still be stored.** When an append or a delete is cancelled or runs out
of time, the server may already have the request, and may carry it out a moment later. So do not read
such an error as "not stored": append the same points again (that is safe), or delete the same window
again.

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

The table above is for listed tenants.

### Unlisted tenants

With `AllowUnlistedTenants: true` a tenant that is not in `Tenants[]` is taken too. Its keyspace is
`CassandraKeyspaceNaming.ForUnlisted(prefix, tenantId)`: as above, but no id is refused for being long
or unusual, and `_` plus 16 hex digits of the id's SHA-256 are added whenever the name alone would not
say which id it came from (cleaning changed the id, letter case included; the name is over 48
characters; and a few rarer cases). Under prefix `telematics`, `a_b` is `telematics_a_b` and `a-b` is
`telematics_a_b_` followed by the digits. A blank id is refused, and so is an id whose keyspace belongs
to a listed tenant.

- `KeyspacePrefix` must have **1 to 24 characters** after cleaning, checked at registration. Without
  one, an id such as `system_auth` would name a system keyspace.
- On a shared cluster, no source's prefix may start with another's followed by `_`: `app` with id
  `logs_acme` names the same keyspace as `app_logs` with id `acme`.
- **To list a tenant that already has data** as an unlisted one, give it that keyspace:
  `Keyspace = CassandraKeyspaceNaming.ForUnlisted(prefix, id)`. Without it the tenant moves to another,
  empty keyspace.
- `Schema.CreateIfMissing` and `EnsureAllTenantsAsync` make nothing for unlisted tenants. Onboard each
  one (below).

## Schema and tenant lifecycle

`ICassandraSchemaManager` is registered keyed by source name (and un-keyed while there is one
Cassandra source):

```csharp
string GenerateCql(string tenantId);
Task EnsureTenantSchemaAsync(string tenantId, CancellationToken ct);
Task EnsureAllTenantsAsync(CancellationToken ct);
Task ClearTenantAsync(string tenantId, CancellationToken ct);
```

**Onboarding.** `EnsureTenantSchemaAsync` creates the keyspace and every registered table, and returns
when they are ready. In production you can apply `GenerateCql(tenantId)` out of band instead.
`GenerateCql` only creates: it gives **no `ALTER TABLE`**.

**Changed point types.** `EnsureTenantSchemaAsync` adds the value columns an existing table does not
have yet. Types are **never changed**: a column of another type than the property throws, and so does a
table whose primary key has a column more or less than the type's (a key column you removed, too). The
table is left as it is. A value column the type no longer has is left alone.

**`Schema.CreateOnFirstUse`** makes a tenant's schema on its first repository call, unlisted tenants
included. It is for development and tests only. **Never use it in production**: any tenant key that
reaches a request would make a keyspace. A tenant's schema is made once per process, so after a
`DROP KEYSPACE` its calls fail until a restart or `EnsureTenantSchemaAsync`.

**Emptying a tenant.** `ClearTenantAsync` deletes every row of every table registered on the source,
for one tenant. **There is no undo.** It creates missing schema first. With `AllowUnlistedTenants`
every id is taken, so **a mistyped id makes a new, empty keyspace** and clears nothing: pass only ids
you know.

- Apache Cassandra truncates. With `auto_snapshot` on (Cassandra's default) the node keeps a snapshot
  of the removed data on disk until you clear it.
- Amazon Keyspaces has no truncate, so each table is dropped and created again as the source defines
  it. **Settings changed by hand on the table (capacity mode, point-in-time recovery, tags) and
  columns the point type no longer has are lost**, and the tenant's reads and writes fail meanwhile.
- A table that conflicts with its point type (above) cannot be cleared; nothing is deleted.
- Stop the tenant's writes first: a row written while it runs may or may not survive.
- The token is honoured between tables only. After a failure or cancellation some tables may be empty,
  and after a failure one may be missing. Wait a moment (a drop may still be under way), then call it
  again, or call `EnsureTenantSchemaAsync`.

**Offboarding** is `DROP KEYSPACE <keyspace>`; there is no API for it.

## Physical model

```
PRIMARY KEY ((<series key columns>, bucket), ts[, <discriminator>])
WITH CLUSTERING ORDER BY (ts DESC)
```

- Series key columns are the public properties of `TSeriesKey` (snake_case); value columns are the
  other public properties of the point (`.Column(p => p.X, "name")` renames one). Supported types:
  `Guid`, `string`, `int`, `long`, `double`, `float`, `decimal`, `bool`, `DateTimeOffset`, `DateTime`,
  enums (stored as text) and their nullable forms; `byte[]` (`blob`) for **value columns only**, not for
  the series key or the discriminator. Anything else fails at registration.
- `bucket` is the timestamp floored to the UTC hour / day / month (`.Bucket(...)`); it bounds partition size.
- Timestamps are stored in **UTC with millisecond precision**: sub-millisecond ticks are dropped and
  the offset is normalised, so re-appending is idempotent and reads return the truncated UTC value.
- **Same series, same millisecond is last-write-wins**; inside one `AppendBatchAsync` call the last point
  of the collection wins, whole. When every reading in a millisecond must be kept, declare
  `.Discriminator(p => p.Sequence)`: it becomes a second clustering column. It must be deterministic per
  reading, or retries would duplicate.
- `AppendBatchAsync` groups points by partition and sends unlogged batches of at most `MaxBatchSize`
  per partition, at most `MaxConcurrentWrites` at a time.

## Retention and expiry

`.Ttl(...)` writes a TTL with every insert (the series' retention). A row can have its own expiry:

```csharp
Task AppendAsync(TPoint point, DateTimeOffset? expiresAt, CancellationToken ct);
Task AppendBatchAsync(IReadOnlyCollection<TPoint> points, Func<TPoint, DateTimeOffset?> expiresAt, CancellationToken ct);
```

- `null` means no expiry of its own: the series' `.Ttl(...)` applies; without one the row has no TTL.
- An expiry that is now or past: the row is **not written**, and a stored copy of it is left as it is.
- The time left is counted in whole seconds, rounded up, and capped at 20 years (630,720,000 s).
- Cassandra can also refuse a write that would expire later than it can store: a default `cassandra:5`
  refuses one past **2038-01-19**. The write fails; in a batch other rows may already be stored.

**On Keyspaces a table takes a TTL only when TTL is switched on for it.** The package switches it on
for tables it creates (also in `GenerateCql`). A table made without the property **keeps it off**, and
a write with a TTL is refused (`TTL is not yet supported`). `EnsureTenantSchemaAsync` does not switch
it on; do that by hand.

## Null values

A `null` value is written as `null`: it replaces the stored value and leaves a tombstone.
`.LeaveNullsUnset()` does not write the column at all, so no tombstone is made and a stored value stays.
**Never use it where a row can be overwritten by a different reading** (same key, millisecond and
discriminator): a field the new reading leaves `null` keeps the old reading's value.

## Deleting

```csharp
Task DeleteRangeAsync(TSeriesKey key, DateTimeOffset from, DateTimeOffset to, CancellationToken ct);
```

Deletes the series' rows in `[from, to)`; `from` must be before `to`. They cannot be brought back.

- It goes bucket by bucket, oldest first, reading times and then deleting in pieces of about
  `MaxRowsPerDelete` rows, because Keyspaces refuses a range delete of more than **1,000 rows**.
- **Every bucket in the window is read, also the empty ones.** Keep the window close to the data: a year
  of hourly buckets is 8,760 reads, one after the other.
- It is not atomic: after a failure or cancellation some rows are already gone. Calling it again with
  the same window is safe.
- **Keyspaces deletes in the background**: deleted rows can still be read for a moment, and rows written
  into the window while it runs may or may not be deleted.
- With a discriminator, **more than 1,000 rows in one millisecond** cannot be deleted on Keyspaces: the
  call throws, with the earlier rows of the window already gone.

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
`since` when that is later, and returns fewer than `count` rather than scanning further. Points dated
after now, as from a device whose clock runs ahead, are not returned; `QueryRangeAsync` returns them.

## Amazon Keyspaces

- `Flavor: Keyspaces`, `Port: 9142`, `LocalDatacenter: <region>`, `Tls.Enabled: true`,
  `Consistency: LocalQuorum`.
- Authentication: **service-specific credentials** (`Auth.Mode: UsernamePassword`). `AwsSigV4` is not
  available — there is no maintained SigV4 authentication plugin for the DataStax C# driver — and
  throws `NotSupportedException` at registration.
- Keyspace and table DDL is asynchronous on Keyspaces; the schema manager polls
  `system_schema_mcs` until `ACTIVE`, and sends schema statements one at a time. A look at the status that
  gets no answer is tried again, until `Schema.ActivePollTimeout`.
- Quotas: by default 256 keyspaces and **256 tables per Region** (adjustable). Keyspace-per-tenant uses
  tenants × series-tables of them: with 2 series per tenant, 256 tables hold 128 tenants.

### What real Keyspaces does

Measured on 2026-12-30 from a machine far from `us-east-1`. Figures, not guarantees.

- A new table took **19 to 50 s** to be ready.
- The first connection took **6.3 s**, longer than the default `RequestTimeout`.
- A range delete of 1,000 rows took effect in **3.6 s**.
- Clearing one table (`ClearTenantAsync`) took about **50 s**.
- A write is billed by the KB, **TTL data included**: a row of about 1,055 bytes with its TTL data was
  billed as two writes, one of 993 bytes as one.
- A read bills what it scans, so a `LIMIT` without a page size bills the whole partition. The package's
  reads of a series set a page size.
- Schema changes sent at once are refused.

## Health check

`cassandra:{name}` runs `SELECT now() FROM system.local` (tags `ready`, `db`, `cassandra`): a readiness check on `/readyz`,
never a liveness one, so an outage does not restart the instance. A failure names the kinds of error, not
their messages, which can hold the user name and the AWS account.

**A Cassandra outage makes the ready check unhealthy**, on every instance at once. If the service must go
on working without Cassandra, do not route all its traffic by `/readyz` as it is: give the load balancer an
endpoint of your own that leaves out the checks tagged `cassandra`.

## Related packages
- [BytLabs.DataAccess](BytLabs.DataAccess.md) — the multiple-data-sources builder and composite unit of work.
- [BytLabs.Application](BytLabs.Application.md) — `ITimeSeriesRepository`, `TimeSeriesQuery`, `TimeSeriesPage`.
- [BytLabs.Domain](BytLabs.Domain.md) — `ITimeSeriesPoint<TSeriesKey>`.
