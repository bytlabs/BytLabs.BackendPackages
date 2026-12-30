Pass if the response:
- wires both stores through services.AddDataAccess(configuration), with
  AddEntityFramework<...>("...", ...).WithRepository<Order, Guid>() and
  AddCassandra("...").WithTimeSeries<TPoint, TSeriesKey>(...)
- models the position as a point implementing ITimeSeriesPoint<TSeriesKey> with a separate
  series-key type, and reads it through ITimeSeriesRepository<,> (QueryRangeAsync with a
  TimeSeriesQuery), not IRepository<,>
- sets retention with .Ttl(TimeSpan.FromDays(90)) and picks a .Bucket(...)
- pages with the continuation token until it is null, and does not treat an empty page as the end
- states that Cassandra writes are not rolled back with the EF transaction

Fail if it registers a Cassandra IRepository, uses LINQ/GraphQL filtering on the positions,
passes a tenant id into the repository, sets UseTransactions on the Cassandra source, or claims
the two stores commit atomically.
