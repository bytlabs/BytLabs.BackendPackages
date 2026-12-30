using System.Diagnostics;
using System.Security.Cryptography;
using BytLabs.DataAccess.Cassandra.Session;
using Cassandra;
using FluentAssertions;
using Xunit.Abstractions;

namespace BytLabs.DataAccess.Cassandra.Test.Keyspaces;

/// <summary>
/// One keyspace, <c>bytlabs_check_{6 hex}</c>, for the whole class, with one table per check. The
/// tables are created one at a time: Keyspaces refuses simultaneous schema statements. Does nothing
/// without settings: xUnit builds the fixture even when every test is skipped.
/// </summary>
public sealed class KeyspacesCheckFixture : IAsyncLifetime
{
    /// <summary>How long a schema change may take before a check gives up.</summary>
    public static readonly TimeSpan SchemaLimit = TimeSpan.FromMinutes(5);

    private const string TtlProperty = " AND CUSTOM_PROPERTIES = {'ttl':{'status':'enabled'}}";

    private static readonly string[] PlainTables =
    [
        "t_ttl", "t_reads", "t_paging", "t_unset", "t_batch", "t_range_delete", "t_add_column", "t_drop_remake", "t_read_after_write", "t_timing"
    ];

    private CassandraSessionFactory? _sessions;
    private KeyspacesSettings? _settings;
    private bool _keyspaceRequested;
    private int _schemaRefusals;

    /// <summary>How often Keyspaces refused a schema statement as one too many at once.</summary>
    public int SchemaRefusals => _schemaRefusals;

    /// <summary>Bucket of every row the checks write.</summary>
    public static readonly DateTimeOffset Bucket = new(2026, 12, 1, 0, 0, 0, TimeSpan.Zero);

    public string Keyspace { get; } = "bytlabs_check_" + Convert.ToHexString(RandomNumberGenerator.GetBytes(3)).ToLowerInvariant();

    public ISession Session => _sessions!.GetSession();

    public TimeSpan KeyspaceCreation { get; private set; }

    /// <summary>Table name to the time from <c>CREATE TABLE</c> until it read <c>ACTIVE</c>.</summary>
    public Dictionary<string, TimeSpan> TableCreation { get; } = new();

    /// <summary>The TTL rows, written at the end of the setup so that the two 15 s waits pass together.</summary>
    public Task<TtlProbe> TtlProbe { get; private set; } = null!;

    public Task<TtlProbe> TtlOffProbe { get; private set; } = null!;

    /// <summary>Every message that is printed or thrown goes through here.</summary>
    public string Mask(string? text) => KeyspacesRedaction.Mask(text, _settings?.Username, _settings?.Password);

    /// <summary>
    /// The error as one masked exception, with no inner exception: a driver error can name the user
    /// (<c>user-at-account</c>) or an ARN, and both hold the AWS account number.
    /// </summary>
    public Exception Masked(string what, Exception e)
        => new InvalidOperationException(Mask($"{what}: {e.GetType().Name}: {e.Message}\n{e.StackTrace}"));

    public async Task InitializeAsync()
    {
        _settings = KeyspacesSettings.TryLoad();
        if (_settings == null)
            return;

        try
        {
            _sessions = new CassandraSessionFactory(_settings.ToConfig("bytlabs_check"));
            // Connected first: when the sign-in fails, there is no keyspace for the cleanup to drop.
            _ = Session;
            var watch = Stopwatch.StartNew();
            _keyspaceRequested = true;
            await SchemaAsync($"CREATE KEYSPACE IF NOT EXISTS {Keyspace} WITH replication = {{'class':'SingleRegionStrategy'}}");
            // system_schema_mcs.keyspaces has no status: the row appears when the keyspace is ready.
            await WaitAsync(KeyspaceExistsAsync, exists => exists, SchemaLimit, _ => $"keyspace {Keyspace} to appear");
            KeyspaceCreation = watch.Elapsed;

            var tables = PlainTables.Select(t => (Name: t, Cql: TableCql(t)))
                // The same table without the TTL property, for Ttl_without_the_table_property.
                .Append((Name: "t_ttl_off", Cql: TableCql("t_ttl_off", ttlProperty: false)))
                // Shaped like truck_points of the design, for Row_of_12_points_is_one_write.
                .Append((Name: "t_points_row", Cql: PointsTableCql("t_points_row")))
                .Append((Name: "t_points_row_11", Cql: PointsTableCql("t_points_row_11")));

            foreach (var (name, cql) in tables)
            {
                var tableWatch = Stopwatch.StartNew();
                await SchemaAsync(cql.Replace("CREATE TABLE ", "CREATE TABLE IF NOT EXISTS "));
                await WaitActiveAsync(name);
                TableCreation[name] = tableWatch.Elapsed;
            }

            TtlProbe = ProbeTtlAsync("t_ttl", withRowThatStays: true);
            TtlOffProbe = ProbeTtlAsync("t_ttl_off", withRowThatStays: false);
            // Finished here so nothing runs beside a check; an error is left for the check that awaits it.
            await Task.WhenAll(TtlProbe, TtlOffProbe).ContinueWith(_ => { });
        }
        catch (Exception e)
        {
            var error = Masked("Keyspaces setup failed", e);
            try
            {
                await DisposeAsync();
            }
            catch (Exception cleanup)
            {
                throw new InvalidOperationException($"{error.Message}\nThe cleanup failed too: {Mask(cleanup.Message)}");
            }

            throw error;
        }
    }

    public async Task DisposeAsync()
    {
        if (_sessions == null)
            return;

        try
        {
            if (_keyspaceRequested)
            {
                // Tried again on any driver error: a table still being created can hold the drop up.
                await SchemaAsync($"DROP KEYSPACE IF EXISTS {Keyspace}", retryAnyError: true);
                await WaitAsync(KeyspaceExistsAsync, exists => !exists, SchemaLimit,
                    _ => $"keyspace {Keyspace} to be gone (check it by hand)");
            }
        }
        catch (Exception e)
        {
            throw Masked($"Cleanup of keyspace {Keyspace} failed (check it by hand)", e);
        }
        finally
        {
            _sessions.Dispose();
            _sessions = null;
        }
    }

    /// <summary>
    /// Sends a schema statement. Refused as one too many at once, it is sent again after 2 s until
    /// <see cref="SchemaLimit"/>; any other error surfaces at once, unless <paramref name="retryAnyError"/>.
    /// </summary>
    public async Task SchemaAsync(string cql, bool retryAnyError = false)
    {
        var watch = Stopwatch.StartNew();
        while (true)
        {
            try
            {
                await Session.ExecuteAsync(new SimpleStatement(cql));
                return;
            }
            catch (DriverException e) when (watch.Elapsed < SchemaLimit && (retryAnyError || IsTooManyAtOnce(e)))
            {
                if (IsTooManyAtOnce(e))
                    Interlocked.Increment(ref _schemaRefusals);
                await Task.Delay(TimeSpan.FromSeconds(2));
            }
        }
    }

    private static bool IsTooManyAtOnce(DriverException e)
        => e is InvalidQueryException && e.Message.Contains("Too many concurrent requests", StringComparison.OrdinalIgnoreCase);

    public string TableCql(string table, bool ttlProperty = true)
        => $"CREATE TABLE {Keyspace}.{table} (k text, bucket timestamp, ts timestamp, d text, v int, b blob, " +
           "PRIMARY KEY ((k, bucket), ts, d)) WITH CLUSTERING ORDER BY (ts DESC, d ASC)" +
           (ttlProperty ? TtlProperty : string.Empty);

    private string PointsTableCql(string table)
        => $"CREATE TABLE {Keyspace}.{table} (company text, truck_key text, bucket timestamp, ts timestamp, d text, " +
           "b blob, received_at timestamp, stored_at timestamp, PRIMARY KEY ((company, truck_key, bucket), ts, d)) " +
           "WITH CLUSTERING ORDER BY (ts DESC, d ASC)" + TtlProperty;

    /// <summary>Writes a row with a 5 s TTL (and one without), and reads the partition at once.</summary>
    private async Task<TtlProbe> ProbeTtlAsync(string table, bool withRowThatStays)
    {
        var insert = $"INSERT INTO {Keyspace}.{table} (k, bucket, ts, d) VALUES (?, ?, ?, ?)";
        var sinceWritten = Stopwatch.StartNew();
        try
        {
            await Session.ExecuteAsync(new SimpleStatement(insert + " USING TTL 5", "a", Bucket, Bucket, "expires"));
        }
        catch (InvalidQueryException e)
        {
            return new TtlProbe(sinceWritten, [], Mask(e.Message));
        }

        if (withRowThatStays)
            await Session.ExecuteAsync(new SimpleStatement(insert, "a", Bucket, Bucket.AddSeconds(1), "stays"));

        var rows = await Session.ExecuteAsync(new SimpleStatement(
            $"SELECT d FROM {Keyspace}.{table} WHERE k = ? AND bucket = ?", "a", Bucket));
        return new TtlProbe(sinceWritten, rows.Select(r => r.GetValue<string>("d")).ToList(), null);
    }

    public async Task<string?> TableStatusAsync(string table)
    {
        var rows = await Session.ExecuteAsync(new SimpleStatement(
            "SELECT status FROM system_schema_mcs.tables WHERE keyspace_name = ? AND table_name = ?", Keyspace, table));
        return rows.FirstOrDefault()?.GetValue<string>("status");
    }

    public Task WaitActiveAsync(string table)
        => WaitAsync(() => TableStatusAsync(table), status => status == "ACTIVE", SchemaLimit,
            status => $"table {Keyspace}.{table} to be ACTIVE (last status: {status ?? "no row"})");

    private async Task<bool> KeyspaceExistsAsync()
    {
        var rows = await Session.ExecuteAsync(new SimpleStatement(
            "SELECT keyspace_name FROM system_schema_mcs.keyspaces WHERE keyspace_name = ?", Keyspace));
        return rows.Any();
    }

    /// <summary>Reads until <paramref name="done"/> accepts the value, or throws with the last value at the deadline.</summary>
    public static async Task<T> WaitAsync<T>(Func<Task<T>> read, Func<T, bool> done, TimeSpan limit, Func<T, string> waitingFor)
    {
        var watch = Stopwatch.StartNew();
        while (true)
        {
            var value = await read();
            if (done(value))
                return value;
            if (watch.Elapsed >= limit)
                throw new TimeoutException($"Waited {limit.TotalSeconds:0} s for {waitingFor(value)}.");
            await Task.Delay(TimeSpan.FromSeconds(1));
        }
    }
}

/// <summary>
/// A TTL write: the time since it, what a read at once found, and why it was refused, if it was.
/// </summary>
public sealed record TtlProbe(Stopwatch SinceWritten, List<string> ReadAtOnce, string? Refusal)
{
    /// <summary>Waits until 15 s have passed since the write.</summary>
    public async Task WaitForExpiryAsync()
    {
        var left = TimeSpan.FromSeconds(15) - SinceWritten.Elapsed;
        if (left > TimeSpan.Zero)
            await Task.Delay(left);
    }
}

/// <summary>
/// What the time-series design needs from real Amazon Keyspaces, in plain CQL through the driver.
/// The Cassandra container cannot show where Keyspaces differs, so these run by hand with a log-in.
/// </summary>
[Trait("Category", "Keyspaces")]
public sealed class KeyspacesCqlChecks(KeyspacesCheckFixture keyspaces, ITestOutputHelper output)
    : IClassFixture<KeyspacesCheckFixture>
{
    private static readonly DateTimeOffset Bucket = KeyspacesCheckFixture.Bucket;

    private ISession Session => keyspaces.Session;

    [KeyspacesFact]
    public Task Keyspace_and_table_become_active() => Guarded(async () =>
    {
        Print($"Keyspace {keyspaces.Keyspace} ready after {keyspaces.KeyspaceCreation.TotalSeconds:0.0} s.");
        Print($"Schema statements refused as too many at once, so far: {keyspaces.SchemaRefusals}.");
        keyspaces.TableCreation.Should().NotBeEmpty();
        foreach (var (table, elapsed) in keyspaces.TableCreation.OrderBy(t => t.Value))
        {
            Print($"Table {table} ACTIVE after {elapsed.TotalSeconds:0.0} s.");
            (await keyspaces.TableStatusAsync(table)).Should().Be("ACTIVE", "that is the status of {0}", table);
        }

        // An observation: CassandraSchemaManager waits for a keyspace by reading this column.
        try
        {
            var rows = await Session.ExecuteAsync(new SimpleStatement(
                "SELECT status FROM system_schema_mcs.keyspaces WHERE keyspace_name = ?", keyspaces.Keyspace));
            Print($"system_schema_mcs.keyspaces status column: {rows.FirstOrDefault()?.GetValue<string>("status") ?? "null"}");
        }
        catch (InvalidQueryException e)
        {
            Print($"system_schema_mcs.keyspaces has NO usable status column: {e.Message}");
        }
    });

    [KeyspacesFact]
    public Task Ttl_per_row_is_kept_and_expired_rows_are_not_returned() => Guarded(async () =>
    {
        var probe = await keyspaces.TtlProbe;
        probe.Refusal.Should().BeNull("the table has TTL switched on");
        probe.ReadAtOnce.Should().BeEquivalentTo(["expires", "stays"], "both rows are there before the TTL ends");

        await probe.WaitForExpiryAsync();

        var rows = await ReadAsync("t_ttl", "a");
        rows.Select(r => r.GetValue<string>("d")).Should().Equal("stays");
    });

    [KeyspacesFact]
    public Task Ttl_without_the_table_property() => Guarded(async () =>
    {
        var probe = await keyspaces.TtlOffProbe;
        if (probe.Refusal != null)
        {
            Print($"REFUSED: {probe.Refusal}");
            return;
        }

        probe.ReadAtOnce.Should().Equal(["expires"], "an accepted row is there before the TTL ends");

        await probe.WaitForExpiryAsync();

        var left = (await ReadAsync("t_ttl_off", "a")).Count;
        Print(left == 0
            ? "ACCEPTED and honoured: the row was gone after 15 s."
            : "ACCEPTED but IGNORED: the row was still there after 15 s.");
    });

    [KeyspacesFact]
    public Task Reads_in_both_orders() => Guarded(async () =>
    {
        for (var i = 0; i < 10; i++)
            await Session.ExecuteAsync(Insert("t_reads", "a", Bucket.AddSeconds(i), "d", v: i));

        async Task<List<int?>> Values(string order)
            => (await ReadAsync("t_reads", "a", $" ORDER BY ts {order}")).Select(r => r.GetValue<int?>("v")).ToList();

        var expected = Enumerable.Range(0, 10).Select(i => (int?)i).ToList();
        (await Values("ASC")).Should().Equal(expected);
        expected.Reverse();
        (await Values("DESC")).Should().Equal(expected);
    });

    [KeyspacesFact]
    public Task Paging_returns_every_row_once() => Guarded(async () =>
    {
        await FillAsync("t_paging", "a", 2500);

        var seen = new List<DateTimeOffset>();
        var pageSizes = new List<int>();
        byte[]? state = null;
        var watch = Stopwatch.StartNew();
        do
        {
            var statement = Select("t_paging", "a").SetPageSize(1000).SetAutoPage(false);
            if (state != null)
                statement.SetPagingState(state);
            var page = await Session.ExecuteAsync(statement);
            var times = page.Select(r => r.GetValue<DateTimeOffset>("ts")).ToList();
            pageSizes.Add(times.Count);
            seen.AddRange(times);
            state = page.PagingState;
            watch.Elapsed.Should().BeLessThan(TimeSpan.FromMinutes(2), "paging must end; pages so far: {0}", string.Join(", ", pageSizes));
        } while (state != null);

        Print($"Page sizes: {string.Join(", ", pageSizes)}");
        pageSizes.Should().HaveCountGreaterThan(1, "2,500 rows do not fit one page of 1,000");
        pageSizes.Should().OnlyContain(size => size <= 1000);
        seen.Should().HaveCount(2500);
        seen.Distinct().Should().HaveCount(2500);
    });

    [KeyspacesFact]
    public Task Unset_fields_read_back_as_null() => Guarded(async () =>
    {
        await Session.ExecuteAsync(Insert("t_unset", "a", Bucket, "d", v: Unset.Value));

        var row = (await ReadAsync("t_unset", "a")).Should().ContainSingle().Subject;
        row.GetValue<int?>("v").Should().BeNull();
    });

    [KeyspacesFact]
    public Task Unlogged_batch_of_30() => Guarded(async () =>
    {
        await Session.ExecuteAsync(Batch("t_batch", "thirty", 0, 30));
        (await ReadAsync("t_batch", "thirty")).Should().HaveCount(30);

        // An observation: what one more statement than the documented limit does. Real Keyspaces took 31.
        try
        {
            await Session.ExecuteAsync(Batch("t_batch", "thirty_one", 0, 31));
        }
        catch (InvalidQueryException e)
        {
            Print($"31 statements in a batch: REFUSED ({e.Message}).");
            return;
        }

        Print($"31 statements in a batch: ACCEPTED; {(await ReadAsync("t_batch", "thirty_one")).Count} rows stored.");
    });

    /// <summary>
    /// The size is arithmetic by Amazon's formula, not what Amazon billed: the driver does not report
    /// consumed capacity. So 100 rows of 12 points and 100 of 11 are written, each size to a table of
    /// its own, and the billed write units are read per table from CloudWatch afterwards.
    /// </summary>
    [KeyspacesFact]
    public Task Row_of_12_points_is_one_write() => Guarded(async () =>
    {
        const int rowsPerTable = 100;
        const int bytesPerPoint = 62;
        const int timestamp = 8;
        var company = Guid.NewGuid().ToString();
        var truckKey = company + ":" + new string('t', 7);
        company.Length.Should().Be(36);
        truckKey.Length.Should().Be(44);
        // The design's hash: 16 hex characters.
        static string Hash() => Convert.ToHexString(RandomNumberGenerator.GetBytes(8)).ToLowerInvariant();

        var partition = KeyspacesRowSize.PartitionKey(company.Length, truckKey.Length, timestamp);
        var clustering = KeyspacesRowSize.Clustering(timestamp, Hash().Length);
        var regular = KeyspacesRowSize.Regular(12 * bytesPerPoint, timestamp, timestamp);
        var size = partition + clustering + regular;
        var longestHash = Enumerable.Range(1, 200)
            .Last(n => partition + KeyspacesRowSize.Clustering(timestamp, n) + regular <= 1024);

        Print($"Partition key {partition} + clustering {clustering} + regular {regular} = {size} bytes (what a write is measured by).");
        Print($"Longest hash that still fits 1,024 bytes: {longestHash} characters.");
        Print($"Stored, with {KeyspacesRowSize.RowMetadata} bytes of row metadata: {size + KeyspacesRowSize.RowMetadata} bytes.");
        Print($"If TTL metadata (16 bytes a regular column) also counts toward a write: {size + 3 * KeyspacesRowSize.TtlPerColumn} bytes.");

        foreach (var (table, points) in new[] { ("t_points_row", 12), ("t_points_row_11", 11) })
        {
            var insert = await Session.PrepareAsync(
                $"INSERT INTO {keyspaces.Keyspace}.{table} (company, truck_key, bucket, ts, d, b, received_at, stored_at) " +
                "VALUES (?, ?, ?, ?, ?, ?, ?, ?) USING TTL 7776000");
            var blob = new byte[points * bytesPerPoint];
            var written = 0;
            var started = DateTimeOffset.UtcNow;
            try
            {
                for (var i = 0; i < rowsPerTable; i++)
                {
                    Random.Shared.NextBytes(blob);
                    var now = DateTimeOffset.UtcNow;
                    var row = insert.Bind(company, truckKey, Bucket, Bucket.AddSeconds(i), Hash(), blob, now, now);
                    // No retries: a row written twice would be billed twice.
                    row.SetRetryPolicy(FallthroughRetryPolicy.Instance);
                    await Session.ExecuteAsync(row);
                    written++;
                }
            }
            finally
            {
                Print($"{keyspaces.Keyspace}.{table}: {written} rows of {points} points ({blob.Length}-byte blob) written, " +
                      $"from {started:yyyy-MM-ddTHH:mm:ss.fffZ} to {DateTimeOffset.UtcNow:yyyy-MM-ddTHH:mm:ss.fffZ} UTC.");
            }

            written.Should().Be(rowsPerTable);
            var back = await Session.ExecuteAsync(new SimpleStatement(
                $"SELECT b FROM {keyspaces.Keyspace}.{table} WHERE company = ? AND truck_key = ? AND bucket = ? LIMIT 1",
                company, truckKey, Bucket));
            back.Single().GetValue<byte[]>("b").Should().HaveCount(points * bytesPerPoint);
        }

        size.Should().BeLessThanOrEqualTo(1024, "a row of 12 points must cost one write");
    });

    [KeyspacesFact]
    public Task Range_delete_up_to_1000_rows() => Guarded(async () =>
    {
        await FillAsync("t_range_delete", "thousand", 1000);
        (await ReadAsync("t_range_delete", "thousand")).Should().HaveCount(1000);

        var watch = Stopwatch.StartNew();
        await Session.ExecuteAsync(RangeDelete("thousand", 1000));
        await KeyspacesCheckFixture.WaitAsync(
            async () => (await ReadAsync("t_range_delete", "thousand")).Count,
            left => left == 0,
            TimeSpan.FromSeconds(60) - watch.Elapsed,
            left => $"1,000 rows to be deleted ({left} left)");
        Print($"1,000 rows gone after {watch.Elapsed.TotalSeconds:0.0} s.");
        watch.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(60));

        // An observation: what one more row than the documented limit does.
        await FillAsync("t_range_delete", "one_more", 1001);
        (await ReadAsync("t_range_delete", "one_more")).Should().HaveCount(1001);
        try
        {
            await Session.ExecuteAsync(RangeDelete("one_more", 1001));
            Print($"1,001 rows: ACCEPTED; {(await ReadAsync("t_range_delete", "one_more")).Count} left right after.");
        }
        catch (InvalidQueryException e)
        {
            Print($"1,001 rows: REFUSED ({e.Message}); {(await ReadAsync("t_range_delete", "one_more")).Count} left.");
        }
    });

    [KeyspacesFact]
    public Task Add_column() => Guarded(async () =>
    {
        var table = $"{keyspaces.Keyspace}.t_add_column";
        await keyspaces.SchemaAsync($"ALTER TABLE {table} ADD c text");

        // The table can still read ACTIVE just after the ALTER, so the write itself is tried until it is taken.
        var insert = new SimpleStatement($"INSERT INTO {table} (k, bucket, ts, d, c) VALUES (?, ?, ?, ?, ?)",
            "a", Bucket, Bucket, "d", "new");
        var watch = Stopwatch.StartNew();
        await KeyspacesCheckFixture.WaitAsync(
            () => TryExecuteAsync(insert),
            error => error == null,
            KeyspacesCheckFixture.SchemaLimit,
            error => $"a write of the new column to be taken. Last error: {error}");
        Print($"Column c writable after {watch.Elapsed.TotalSeconds:0.0} s.");
        await keyspaces.WaitActiveAsync("t_add_column");

        var select = new SimpleStatement($"SELECT c FROM {table} WHERE k = ? AND bucket = ?", "a", Bucket);
        await KeyspacesCheckFixture.WaitAsync(
            async () =>
            {
                try
                {
                    var rows = await Session.ExecuteAsync(select);
                    return rows.SingleOrDefault()?.GetValue<string>("c") ?? "no value";
                }
                catch (DriverException e)
                {
                    return keyspaces.Mask(e.Message);
                }
            },
            read => read == "new",
            KeyspacesCheckFixture.SchemaLimit,
            read => $"column c to read back as 'new'. Last read: {read}");
    });

    [KeyspacesFact]
    public Task Drop_and_remake_a_table() => Guarded(async () =>
    {
        var prepared = await Session.PrepareAsync(InsertCql("t_drop_remake"));
        await Session.ExecuteAsync(prepared.Bind("before", Bucket, Bucket, "d", 1, Array.Empty<byte>()));

        var watch = Stopwatch.StartNew();
        await keyspaces.SchemaAsync($"DROP TABLE {keyspaces.Keyspace}.t_drop_remake");
        await KeyspacesCheckFixture.WaitAsync(
            () => keyspaces.TableStatusAsync("t_drop_remake"),
            status => status == null,
            KeyspacesCheckFixture.SchemaLimit,
            status => $"the dropped table to be gone (last status: {status})");
        Print($"Table gone after {watch.Elapsed.TotalSeconds:0.0} s.");

        watch.Restart();
        await keyspaces.SchemaAsync(keyspaces.TableCql("t_drop_remake"));
        await keyspaces.WaitActiveAsync("t_drop_remake");
        Print($"Table ACTIVE again after {watch.Elapsed.TotalSeconds:0.0} s.");

        var tries = 0;
        await KeyspacesCheckFixture.WaitAsync(
            async () =>
            {
                tries++;
                var error = await TryExecuteAsync(prepared.Bind("after", Bucket, Bucket, "d", 2, Array.Empty<byte>()));
                if (error != null)
                    Print($"Try {tries} of the insert prepared before the drop failed: {error}");
                return error;
            },
            error => error == null,
            TimeSpan.FromMinutes(1),
            error => $"the insert prepared before the drop to work. Last error: {error}");
        Print($"The insert prepared before the drop worked on try {tries}.");

        (await ReadAsync("t_drop_remake", "after")).Should().ContainSingle();
        (await ReadAsync("t_drop_remake", "before")).Should().BeEmpty();
    });

    [KeyspacesFact]
    public Task Read_right_after_write() => Guarded(async () =>
    {
        var insert = await Session.PrepareAsync(InsertCql("t_read_after_write"));
        var select = await Session.PrepareAsync(SelectCql("t_read_after_write"));
        var missed = new List<int>();

        for (var i = 0; i < 200; i++)
        {
            await Session.ExecuteAsync(insert.Bind($"k{i}", Bucket, Bucket, "d", i, Array.Empty<byte>()));
            var rows = await Session.ExecuteAsync(select.Bind($"k{i}", Bucket));
            if (rows.FirstOrDefault()?.GetValue<int?>("v") != i)
                missed.Add(i);
        }

        missed.Should().BeEmpty("a LocalQuorum read right after a write must find it ({0} of 200 did not)", missed.Count);
    });

    [KeyspacesFact]
    public Task Time_per_call() => Guarded(async () =>
    {
        const int warmUp = 10;
        const int calls = 200;
        var insert = await Session.PrepareAsync(InsertCql("t_timing"));
        var select = await Session.PrepareAsync(SelectCql("t_timing"));
        var blob = new byte[200];

        BoundStatement One(string k, int i) => insert.Bind(k, Bucket, Bucket.AddSeconds(i), "d", i, blob);

        async Task Measure(string name, Func<int, Task> call)
        {
            var times = new List<double>(calls);
            for (var i = 0; i < warmUp + calls; i++)
            {
                var watch = Stopwatch.StartNew();
                await call(i);
                if (i >= warmUp)
                    times.Add(watch.Elapsed.TotalMilliseconds);
            }

            times.Sort();
            var median = (times[calls / 2 - 1] + times[calls / 2]) / 2;
            var p95 = times[(int)Math.Ceiling(calls * 0.95) - 1];
            Print($"{name}: median {median:0.0} ms, 95th percentile {p95:0.0} ms ({calls} calls).");
        }

        await Measure("Single write", i => Session.ExecuteAsync(One("single", i)));
        await Measure("Batch of 3", i =>
        {
            var batch = new BatchStatement().SetBatchType(BatchType.Unlogged);
            for (var row = 0; row < 3; row++)
                batch.Add(One("batched", i * 3 + row));
            return Session.ExecuteAsync(batch);
        });
        await Measure("Read of one row", async i =>
        {
            var rows = await Session.ExecuteAsync(select.Bind("single", Bucket));
            rows.First();
        });
    });

    private string InsertCql(string table)
        => $"INSERT INTO {keyspaces.Keyspace}.{table} (k, bucket, ts, d, v, b) VALUES (?, ?, ?, ?, ?, ?)";

    private string SelectCql(string table)
        => $"SELECT * FROM {keyspaces.Keyspace}.{table} WHERE k = ? AND bucket = ? LIMIT 1";

    private SimpleStatement Insert(string table, string k, DateTimeOffset ts, string d, object? v = null, int? ttlSeconds = null)
        => new(InsertCql(table) + (ttlSeconds == null ? string.Empty : $" USING TTL {ttlSeconds}"),
            k, Bucket, ts, d, v ?? 0, Array.Empty<byte>());

    private IStatement Select(string table, string k, string order = "")
        => new SimpleStatement($"SELECT * FROM {keyspaces.Keyspace}.{table} WHERE k = ? AND bucket = ?{order}", k, Bucket);

    /// <summary>Every row of the partition; the driver fetches the further pages while it is enumerated.</summary>
    private async Task<List<Row>> ReadAsync(string table, string k, string order = "")
        => (await Session.ExecuteAsync(Select(table, k, order))).ToList();

    /// <summary>An unlogged batch of rows one second apart.</summary>
    private BatchStatement Batch(string table, string k, int first, int count)
    {
        var batch = new BatchStatement().SetBatchType(BatchType.Unlogged);
        for (var i = first; i < first + count; i++)
            batch.Add(Insert(table, k, Bucket.AddSeconds(i), "d", v: i));
        return batch;
    }

    /// <summary>
    /// Writes rows 0 to <paramref name="count"/>-1, one batch of 30 at a time so that the partition is not
    /// throttled. A batch that times out or is turned away is written again (the same rows) until a deadline.
    /// </summary>
    private async Task FillAsync(string table, string k, int count)
    {
        foreach (var rows in Enumerable.Range(0, count).Chunk(30))
        {
            var watch = Stopwatch.StartNew();
            while (true)
            {
                try
                {
                    await Session.ExecuteAsync(Batch(table, k, rows[0], rows.Length));
                    break;
                }
                catch (Exception e) when (IsThrottled(e) && watch.Elapsed < TimeSpan.FromMinutes(1))
                {
                    Print($"Batch from row {rows[0]} of {table} written again after: {e.Message}");
                    await Task.Delay(TimeSpan.FromSeconds(1));
                }
            }
        }
    }

    private static bool IsThrottled(Exception e) => e switch
    {
        WriteTimeoutException or WriteFailureException or OverloadedException or OperationTimedOutException => true,
        NoHostAvailableException none => none.Errors.Count > 0 && none.Errors.Values.All(IsThrottled),
        _ => false
    };

    private SimpleStatement RangeDelete(string k, int rows)
    {
        var statement = new SimpleStatement(
            $"DELETE FROM {keyspaces.Keyspace}.t_range_delete WHERE k = ? AND bucket = ? AND ts >= ? AND ts < ?",
            k, Bucket, Bucket, Bucket.AddSeconds(rows));
        statement.SetReadTimeoutMillis(60_000);
        return statement;
    }

    /// <summary><c>null</c> when the statement ran, else the driver's message.</summary>
    private async Task<string?> TryExecuteAsync(IStatement statement)
    {
        try
        {
            await Session.ExecuteAsync(statement);
            return null;
        }
        catch (DriverException e)
        {
            return keyspaces.Mask(e.Message);
        }
    }

    private void Print(string message) => output.WriteLine(keyspaces.Mask(message));

    /// <summary>Runs a check so that whatever it throws reaches the console masked.</summary>
    private async Task Guarded(Func<Task> check)
    {
        try
        {
            await check();
        }
        catch (Exception e)
        {
            throw keyspaces.Masked("The check failed", e);
        }
    }
}

/// <summary>
/// The encoded size of a row by Amazon's formula, see "Estimate row size in Amazon Keyspaces":
/// https://docs.aws.amazon.com/keyspaces/latest/devguide/calculating-row-size.html
/// Arguments are the byte lengths of the values. Every column also carries its column id, one byte
/// in a table of up to 62 columns.
/// </summary>
internal static class KeyspacesRowSize
{
    /// <summary>Added to the stored size of a row, not to the size a write is measured by.</summary>
    public const int RowMetadata = 100;

    /// <summary>Extra bytes a scalar column carries when written with a TTL.</summary>
    public const int TtlPerColumn = 16;

    private const int ColumnId = 1;

    /// <summary>Each value is stored twice, with 3 bytes of metadata.</summary>
    public static int PartitionKey(params int[] bytes) => bytes.Sum(b => 2 * b + ColumnId + 3);

    /// <summary>Each value is stored twice, with 1 byte of metadata for every 5 bytes (rounded up).</summary>
    public static int Clustering(params int[] bytes) => bytes.Sum(b => 2 * b + (b + 4) / 5 + ColumnId);

    public static int Regular(params int[] bytes) => bytes.Sum(b => b + ColumnId);
}
