using System.Diagnostics;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using BytLabs.DataAccess.Cassandra.Configuration;
using BytLabs.DataAccess.Cassandra.Schema;
using BytLabs.DataAccess.Cassandra.Session;
using BytLabs.DataAccess.Cassandra.Tenancy;
using BytLabs.DataAccess.Cassandra.Test.Model;
using BytLabs.DataAccess.Cassandra.TimeSeries;
using BytLabs.Application.DataAccess.TimeSeries;
using BytLabs.Domain.TimeSeries;
using BytLabs.Infrastructure.Exceptions;
using Cassandra;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Testing;

namespace BytLabs.DataAccess.Cassandra.Test;

[Collection("cassandra")]
public class SessionTests(CassandraFixture cassandra)
{
    /// <summary>An address nothing answers on (TEST-NET-1, RFC 5737).</summary>
    private const string Unreachable = "192.0.2.1";

    private static readonly DateTimeOffset T0 = new(2026, 1, 1, 10, 0, 0, TimeSpan.Zero);

    [Fact, Trait("Category", "Cassandra")]
    public async Task Session_connects_and_health_check_is_healthy()
    {
        using var factory = new CassandraSessionFactory(cassandra.Config("bytlabs_it", "Test"));
        var check = new CassandraHealthCheck(factory);

        var result = await check.CheckHealthAsync(new HealthCheckContext
        {
            Registration = new HealthCheckRegistration("cassandra:test", check, HealthStatus.Unhealthy, null)
        });

        result.Status.Should().Be(HealthStatus.Healthy, result.Description);
        (await factory.GetSessionAsync(CancellationToken.None)).Keyspace.Should().BeNullOrEmpty();
    }

    [Fact]
    public async Task A_failed_health_check_names_the_kinds_of_error_and_not_the_error_itself()
    {
        // Never started, so the port is closed.
        using var relay = new TcpRelay("127.0.0.1", 1);
        using var factory = new CassandraSessionFactory(new CassandraDatabaseConfiguration { ContactPoints = ["127.0.0.1"], Port = relay.Port });

        var result = await new CassandraHealthCheck(factory).CheckHealthAsync(new HealthCheckContext());

        result.Status.Should().Be(HealthStatus.Unhealthy);
        result.Exception.Should().BeNull("it can name the user and the AWS account");
        result.Description.Should().Contain(nameof(NoHostAvailableException)).And.NotContain("127.0.0.1");
    }

    [Fact]
    public async Task Unreachable_server_fails_within_the_request_timeout()
    {
        using var factory = new CassandraSessionFactory(UnreachableConfig());
        var watch = Stopwatch.StartNew();

        var act = () => factory.ExecuteAsync(Ping(), CancellationToken.None);

        (await act.Should().ThrowAsync<DataSourceUnavailableException>().WithMessage("Cassandra cannot be reached."))
            .Which.InnerException.Should().NotBeNull();
        watch.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(7));
    }

    [Fact]
    public async Task After_a_failed_connect_calls_fail_at_once()
    {
        using var factory = new CassandraSessionFactory(UnreachableConfig());
        var act = () => factory.ExecuteAsync(Ping(), CancellationToken.None);
        await act.Should().ThrowAsync<InfrastructureException>();

        var watch = Stopwatch.StartNew();
        var error = await Record.ExceptionAsync(act);
        watch.Stop();

        error.Should().BeOfType<DataSourceUnavailableException>();
        watch.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(1));
    }

    [Fact]
    public async Task Callers_do_not_hold_threads_while_connecting()
    {
        const int connects = 32;
        // Threads for all of them at once: a connect that held one would show as a busy thread the whole time.
        ThreadPool.GetMinThreads(out var workers, out var ports);
        ThreadPool.SetMinThreads(Math.Max(workers, 2 * connects), ports);
        var factories = Enumerable.Range(0, connects).Select(_ => new CassandraSessionFactory(new CassandraDatabaseConfiguration
        {
            ContactPoints = [Unreachable],
            ConnectTimeout = TimeSpan.FromSeconds(4),
            RequestTimeout = TimeSpan.FromSeconds(10),
        })).ToList();
        try
        {
            var watch = Stopwatch.StartNew();
            var connecting = factories.Select(f => f.GetSessionAsync(CancellationToken.None)).ToList();
            watch.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(1), "no caller waits");

            // Not from the start: at first the connects are only being started.
            await Task.Delay(TimeSpan.FromSeconds(1));
            var fewestBusy = int.MaxValue;
            while (watch.Elapsed < TimeSpan.FromSeconds(3))
            {
                ThreadPool.GetMaxThreads(out var most, out _);
                ThreadPool.GetAvailableThreads(out var free, out _);
                fewestBusy = Math.Min(fewestBusy, most - free);
                await Task.Delay(50);
            }

            connecting.Should().OnlyContain(c => !c.IsCompleted, "the threads are counted while all are connecting");
            fewestBusy.Should().BeLessThan(connects / 2);
            foreach (var connect in connecting)
                await FluentActions.Awaiting(() => connect).Should().ThrowAsync<InfrastructureException>();
        }
        finally
        {
            factories.ForEach(f => f.Dispose());
            ThreadPool.SetMinThreads(workers, ports);
        }
    }

    [Fact, Trait("Category", "Cassandra")]
    public async Task Many_callers_share_one_connect()
    {
        using var factory = new CassandraSessionFactory(cassandra.Config("bytlabs_it", "Test"));

        var sessions = await Task.WhenAll(Enumerable.Range(0, 50)
            .Select(_ => Task.Run(() => factory.GetSessionAsync(CancellationToken.None))));

        sessions.Distinct().Should().ContainSingle();
    }

    [Fact, Trait("Category", "Cassandra")]
    public async Task Connects_again_when_the_server_comes_back()
    {
        using var relay = Relay();
        using var factory = new CassandraSessionFactory(Config(relay, c => c.ReconnectDelay = TimeSpan.FromSeconds(1)));
        var act = () => factory.ExecuteAsync(Ping(), CancellationToken.None);
        await act.Should().ThrowAsync<InfrastructureException>();

        relay.Start();

        await SucceedsWithinAsync(act, TimeSpan.FromSeconds(5));
    }

    [Fact, Trait("Category", "Cassandra")]
    public async Task A_session_that_lost_its_connections_recovers()
    {
        using var relay = Relay();
        relay.Start();
        using var factory = new CassandraSessionFactory(Config(relay, c => c.ReconnectDelay = TimeSpan.FromSeconds(1)));
        var act = () => factory.ExecuteAsync(Ping(), CancellationToken.None);
        await act();
        var session = await factory.GetSessionAsync(CancellationToken.None);

        relay.Stop();
        await act.Should().ThrowAsync<DataSourceUnavailableException>().WithMessage("Cassandra cannot be reached.");
        relay.Start();

        await SucceedsWithinAsync(act, TimeSpan.FromSeconds(15));
        (await factory.GetSessionAsync(CancellationToken.None)).Should().BeSameAs(session);
    }

    [Fact, Trait("Category", "Cassandra")]
    public async Task Schema_work_waits_for_a_connect_that_takes_longer_than_the_request_timeout()
    {
        using var relay = Relay();
        relay.Start();
        var limit = TimeSpan.FromSeconds(2);
        // Connecting takes more than four answers, so more than 3.2 s; each of them is well within the limit.
        relay.Delay = TimeSpan.FromMilliseconds(800);
        var config = Config(relay, c => c.RequestTimeout = limit);
        using var factory = new CassandraSessionFactory(config);

        var watch = Stopwatch.StartNew();
        var schema = SchemaManager(config, factory).EnsureTenantSchemaAsync("Test", CancellationToken.None);
        var read = await Record.ExceptionAsync(() => factory.ExecuteAsync(Ping(), CancellationToken.None));
        var readTook = watch.Elapsed;
        var connecting = !schema.IsCompleted;
        // Only the connect is slow.
        relay.Delay = TimeSpan.Zero;

        read.Should().BeOfType<DataSourceUnavailableException>().Which.InnerException.Should().BeOfType<TimeoutException>();
        readTook.Should().BeLessThan(limit + TimeSpan.FromSeconds(1.5));
        connecting.Should().BeTrue();
        await FluentActions.Awaiting(() => schema).Should().NotThrowAsync();
    }

    [Fact]
    public async Task Schema_work_stops_waiting_at_the_connection_wait()
    {
        var config = UnreachableConfig();
        config.KeyspacePrefix = "bytlabs_ts";
        config.Tenants = [new CassandraTenantConfiguration { TenantId = "Test" }];
        config.ConnectTimeout = TimeSpan.FromSeconds(20);
        config.Schema.ConnectionWait = TimeSpan.FromSeconds(1);
        using var factory = new CassandraSessionFactory(config);
        var watch = Stopwatch.StartNew();

        var act = () => SchemaManager(config, factory).ClearTenantAsync("Test", CancellationToken.None);

        await act.Should().ThrowAsync<DataSourceUnavailableException>().WithMessage("Cassandra cannot be reached.");
        // Neither the request timeout of 5 s nor the connect itself.
        watch.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(4));
    }

    [Fact]
    public async Task Schema_work_fails_with_the_cause_when_the_connect_fails()
    {
        // Never started, so the port is closed.
        using var relay = new TcpRelay("127.0.0.1", 1);
        var config = new CassandraDatabaseConfiguration
        {
            ContactPoints = ["127.0.0.1"],
            Port = relay.Port,
            KeyspacePrefix = "bytlabs_ts",
            Tenants = [new CassandraTenantConfiguration { TenantId = "Test" }],
            ReconnectDelay = TimeSpan.FromMinutes(5),
            Schema = { ConnectionWait = TimeSpan.FromMinutes(5) },
        };
        using var factory = new CassandraSessionFactory(config);
        var watch = Stopwatch.StartNew();

        var act = () => SchemaManager(config, factory).EnsureAllTenantsAsync(CancellationToken.None);

        (await act.Should().ThrowAsync<DataSourceUnavailableException>()).Which.InnerException.Should().BeOfType<NoHostAvailableException>();
        // Again, inside the reconnect delay.
        await act.Should().ThrowAsync<InfrastructureException>();
        watch.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(30));
    }

    [Fact, Trait("Category", "Cassandra")]
    public async Task The_host_connects_when_it_starts()
    {
        using var relay = Relay();
        relay.Start();
        using var host = HostWith(Config(relay));

        await host.StartAsync();

        // One connection to look at the cluster, and those of the session, which come last.
        await UntilAsync(() => relay.Open > 1);
        await host.StopAsync();
    }

    [Fact]
    public async Task The_host_starts_and_stops_at_once_when_the_server_cannot_be_reached()
    {
        var config = UnreachableConfig();
        config.ConnectTimeout = TimeSpan.FromSeconds(30);
        using var host = HostWith(config);
        var watch = Stopwatch.StartNew();

        await host.StartAsync();
        await host.StopAsync();

        watch.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task A_failed_connect_at_host_start_is_a_warning_without_the_error_itself()
    {
        using var relay = new TcpRelay("127.0.0.1", 1);
        using var host = HostWith(new CassandraDatabaseConfiguration { ContactPoints = ["127.0.0.1"], Port = relay.Port });
        var logs = host.Services.GetFakeLogCollector();
        List<FakeLogRecord> Warnings() => logs.GetSnapshot().Where(r => r.Level == LogLevel.Warning).ToList();

        await host.StartAsync();

        await UntilAsync(() => Warnings().Count > 0);
        var warning = Warnings().Should().ContainSingle().Subject;
        warning.Message.Should().Contain("'Telemetry'").And.Contain(nameof(NoHostAvailableException));
        warning.Exception.Should().BeNull("it can name the user and the AWS account");
        await host.StopAsync();
    }

    [Fact]
    public void The_warning_names_the_kinds_of_error_and_nothing_they_say()
    {
        var error = new InfrastructureException("Cassandra cannot be reached.", new NoHostAvailableException(new Dictionary<IPEndPoint, Exception>
        {
            [new IPEndPoint(IPAddress.Loopback, 1)] = new AuthenticationException("checker-at-123456789012 may not log in"),
            [new IPEndPoint(IPAddress.Loopback, 2)] = new SocketException((int)SocketError.ConnectionRefused),
        }));

        CassandraConnectionStarter.KindsOf(error).Should().Be(
            "Cassandra.NoHostAvailableException, Cassandra.AuthenticationException, System.Net.Sockets.SocketException (ConnectionRefused)");
    }

    [Fact, Trait("Category", "Cassandra")]
    public async Task A_cancelled_caller_does_not_cancel_the_connect_for_others()
    {
        using var factory = new CassandraSessionFactory(cassandra.Config("bytlabs_it", "Test"));
        using var cancel = new CancellationTokenSource();
        var cancelled = factory.GetSessionAsync(cancel.Token);
        var other = factory.GetSessionAsync(CancellationToken.None);

        cancel.Cancel();

        await FluentActions.Awaiting(() => cancelled).Should().ThrowAsync<OperationCanceledException>();
        (await other).Should().NotBeNull();
    }

    [Fact, Trait("Category", "Cassandra")]
    public async Task Disposing_while_connecting_leaves_no_connection_open()
    {
        using var relay = Relay();
        relay.Start();
        var factory = new CassandraSessionFactory(Config(relay));
        var connecting = factory.GetSessionAsync(CancellationToken.None);
        await UntilAsync(() => relay.Open > 0);

        factory.Dispose();

        // Finished already on a slow PC; otherwise the connect ends as disposed.
        (await Record.ExceptionAsync(() => connecting)).Should().Match<Exception?>(e => e == null || e is ObjectDisposedException);
        await UntilAsync(() => relay.Open == 0);
        await FluentActions.Awaiting(() => factory.GetSessionAsync(CancellationToken.None)).Should().ThrowAsync<ObjectDisposedException>();
    }

    [Fact, Trait("Category", "Cassandra")]
    public async Task A_cancelled_batch_stops_waiting()
    {
        using var relay = Relay();
        relay.Start();
        // A long limit, so that only the token can end the wait.
        using var h = await TimeSeriesHarness.CreateAsync(Config(relay, c => c.RequestTimeout = TimeSpan.FromMinutes(1)), "cancelled_batch");
        await h.Repository.AppendBatchAsync(Readings(1), CancellationToken.None);
        relay.GoSilent();
        using var cancel = new CancellationTokenSource();
        var batch = h.Repository.AppendBatchAsync(Readings(100), cancel.Token);
        await Task.Delay(200);
        batch.IsCompleted.Should().BeFalse();

        var watch = Stopwatch.StartNew();
        cancel.Cancel();
        var error = await Record.ExceptionAsync(() => batch);
        watch.Stop();

        error.Should().BeAssignableTo<OperationCanceledException>();
        watch.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(1));
    }

    [Fact, Trait("Category", "Cassandra")]
    public async Task A_silent_server_ends_every_call_at_the_request_timeout()
    {
        using var h = await TimeSeriesHarness.CreateAsync(cassandra, "silent");
        var device = Guid.NewGuid();
        var key = new SensorKey(device, "temp");
        var query = new TimeSeriesQuery(T0, T0.AddDays(1), PageSize: 1);
        await h.Repository.AppendBatchAsync(Readings(3, device), CancellationToken.None);
        var token = (await h.Repository.QueryRangeAsync(key, query, CancellationToken.None)).ContinuationToken;
        token.Should().NotBeNull();

        using var relay = Relay();
        relay.Start();
        using var sessions = new CassandraSessionFactory(Config(relay, c => c.RequestTimeout = TimeSpan.FromSeconds(2)));
        var repository = h.RepositoryOver(sessions);
        await SucceedsWithinAsync(() => repository.AppendAsync(Readings(1)[0], CancellationToken.None), TimeSpan.FromSeconds(20));
        await SucceedsWithinAsync(() => repository.QueryRangeAsync(key, query, CancellationToken.None), TimeSpan.FromSeconds(20));
        relay.GoSilent();

        async Task Ends(Func<Task> call)
        {
            var watch = Stopwatch.StartNew();
            await call.Should().ThrowAsync<TimeoutException>();
            // Twice the limit is 4 s: the limit is for the call, not for each step of it.
            watch.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(3.5));
        }

        await Ends(() => repository.AppendAsync(Readings(1)[0], CancellationToken.None));
        await Ends(() => repository.AppendBatchAsync(Readings(100), CancellationToken.None));
        await Ends(() => repository.QueryRangeAsync(key, query, CancellationToken.None));
        // Not "Invalid continuation token.": the token is good.
        await Ends(() => repository.QueryRangeAsync(key, query with { ContinuationToken = token }, CancellationToken.None));
        // A statement that is not prepared yet.
        await Ends(() => h.RepositoryOver(sessions).AppendAsync(Readings(1)[0], CancellationToken.None));
    }

    [Fact, Trait("Category", "Cassandra")]
    public async Task A_page_may_take_longer_than_the_request_timeout_when_each_read_does_not()
    {
        const int days = 12;
        using var h = await TimeSeriesHarness.CreateAsync(cassandra, "slow_page");
        var device = Guid.NewGuid();
        await h.Repository.AppendBatchAsync(Enumerable.Range(0, days)
            .Select(i => new SensorReading(device, "temp", T0.AddDays(i), i)).ToList(), CancellationToken.None);
        using var relay = Relay();
        relay.Start();
        var limit = TimeSpan.FromSeconds(3);
        using var sessions = new CassandraSessionFactory(Config(relay, c => c.RequestTimeout = limit));
        var repository = h.RepositoryOver(sessions);
        var read = () => repository.QueryRangeAsync(new SensorKey(device, "temp"), new TimeSeriesQuery(T0, T0.AddDays(days)), CancellationToken.None);
        await SucceedsWithinAsync(read, TimeSpan.FromSeconds(20));
        relay.Delay = TimeSpan.FromMilliseconds(400);

        var watch = Stopwatch.StartNew();
        var page = await read();

        watch.Elapsed.Should().BeGreaterThan(limit);
        page.Items.Should().HaveCount(days);
    }

    [Fact, Trait("Category", "Cassandra")]
    public async Task Preparing_does_not_wait_for_every_server()
    {
        using var factory = new CassandraSessionFactory(cassandra.Config("bytlabs_it", "Test"));

        var session = await factory.GetSessionAsync(CancellationToken.None);

        session.Cluster.Configuration.QueryOptions.IsPrepareOnAllHosts().Should().BeFalse();
    }

    [Fact, Trait("Category", "Cassandra")]
    public async Task A_failed_prepare_is_not_kept()
    {
        using var h = await TimeSeriesHarness.CreateAsync(cassandra, "prepare_again");
        var statements = new PreparedStatementCache(h.Sessions);
        var table = $"{h.KeyspaceOf("Test")}.prepared_later";
        var act = () => statements.GetAsync($"SELECT a FROM {table}", CancellationToken.None);
        await h.Session.ExecuteAsync(new SimpleStatement($"DROP TABLE IF EXISTS {table}"));
        await act.Should().ThrowAsync<InvalidQueryException>();

        await h.Session.ExecuteAsync(new SimpleStatement($"CREATE TABLE {table} (a int PRIMARY KEY)"));

        await act.Should().NotThrowAsync();
    }

    [Fact, Trait("Category", "Cassandra")]
    public async Task A_cancelled_caller_does_not_cancel_a_prepare_for_others()
    {
        using var factory = new CassandraSessionFactory(cassandra.Config("bytlabs_it", "Test"));
        var statements = new PreparedStatementCache(factory);
        await factory.GetSessionAsync(CancellationToken.None);
        const string cql = "SELECT key FROM system.local";
        using var cancel = new CancellationTokenSource();
        var cancelled = statements.GetAsync(cql, cancel.Token);
        var other = statements.GetAsync(cql, CancellationToken.None);

        cancel.Cancel();

        // The prepare can have finished before the cancel.
        (await Record.ExceptionAsync(() => cancelled)).Should().Match<Exception?>(e => e == null || e is OperationCanceledException);
        (await statements.GetAsync(cql, CancellationToken.None)).Should().BeSameAs(await other);
    }

    private static CassandraDatabaseConfiguration UnreachableConfig() => new() { ContactPoints = [Unreachable] };

    private TcpRelay Relay() => new(cassandra.ContactPoint, cassandra.Port);

    private CassandraDatabaseConfiguration Config(TcpRelay relay, Action<CassandraDatabaseConfiguration>? configure = null)
    {
        var config = cassandra.Config("bytlabs_ts", "Test");
        config.ContactPoints = ["127.0.0.1"];
        config.Port = relay.Port;
        configure?.Invoke(config);
        return config;
    }

    private static CassandraSchemaManager SchemaManager(CassandraDatabaseConfiguration config, CassandraSessionFactory sessions)
        => new(config, new CassandraKeyspaceResolver(config, null), sessions, []);

    private static IHost HostWith(CassandraDatabaseConfiguration config) => new HostBuilder()
        .ConfigureServices(services =>
        {
            services.AddFakeLogging();
            services.AddDataAccess().AddCassandra("Telemetry", config);
        })
        .Build();

    private static IStatement Ping() => new SimpleStatement("SELECT now() FROM system.local").SetIdempotence(true);

    private static List<SensorReading> Readings(int count, Guid? device = null)
    {
        var id = device ?? Guid.NewGuid();
        return Enumerable.Range(0, count).Select(i => new SensorReading(
            id, "temp", T0.AddSeconds(i), i)).ToList();
    }

    private static async Task SucceedsWithinAsync(Func<Task> act, TimeSpan limit)
    {
        var watch = Stopwatch.StartNew();
        while (await Record.ExceptionAsync(act) is { } error)
        {
            watch.Elapsed.Should().BeLessThan(limit, "the last call failed with {0}", error);
            await Task.Delay(50);
        }

        watch.Elapsed.Should().BeLessThan(limit);
    }

    private static async Task UntilAsync(Func<bool> done)
    {
        var watch = Stopwatch.StartNew();
        while (!done())
        {
            watch.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(20));
            await Task.Delay(5);
        }
    }
}

public class LimitedRequestTests
{
    private static readonly TimeSpan Long = TimeSpan.FromMinutes(1);

    public static TheoryData<Exception> BusyErrors() => new()
    {
        new WriteTimeoutException(ConsistencyLevel.LocalQuorum, 0, 2, "SIMPLE"),
        new ReadTimeoutException(ConsistencyLevel.LocalQuorum, 0, 2, false),
        new OverloadedException("busy"),
        // How the driver reports a prepare that every server turned away.
        new NoHostAvailableException(new Dictionary<IPEndPoint, Exception>
        {
            [new IPEndPoint(IPAddress.Loopback, 1)] = new OverloadedException("busy")
        }),
    };

    public static TheoryData<Exception> OtherErrors() => new()
    {
        new InvalidQueryException("no such table"),
        new UnavailableException(ConsistencyLevel.LocalQuorum, 2, 1),
        new ServerErrorException("bug"),
        new UnauthorizedException("no"),
    };

    [Theory, MemberData(nameof(BusyErrors))]
    public async Task A_busy_server_is_tried_again(Exception busy)
    {
        var calls = 0;

        var result = await LimitedRequest.RunAsync(
            _ => ++calls <= 2 ? Task.FromException<string>(busy) : Task.FromResult("done"), true, Deadline.After(Long), CancellationToken.None);

        result.Should().Be("done");
        calls.Should().Be(3);
    }

    [Theory, MemberData(nameof(BusyErrors))]
    public async Task A_server_that_stays_busy_ends_within_the_limit_with_its_own_error(Exception busy)
    {
        var limit = TimeSpan.FromSeconds(1);
        var calls = 0;
        var watch = Stopwatch.StartNew();

        var act = () => LimitedRequest.RunAsync(_ =>
        {
            calls++;
            return Task.FromException<string>(busy);
        }, true, Deadline.After(limit), CancellationToken.None);

        (await act.Should().ThrowAsync<TimeoutException>()).Which.InnerException.Should().BeSameAs(busy);
        calls.Should().BeGreaterThan(1);
        // It gives up before a wait that would pass the limit; the rest is room for a busy PC.
        watch.Elapsed.Should().BeLessThan(limit + TimeSpan.FromSeconds(1));
    }

    [Theory, MemberData(nameof(OtherErrors))]
    public async Task Another_error_is_not_tried_again(Exception other)
    {
        var calls = 0;

        var act = () => LimitedRequest.RunAsync(_ =>
        {
            calls++;
            return Task.FromException<string>(other);
        }, true, Deadline.After(Long), CancellationToken.None);

        (await act.Should().ThrowAsync<DriverException>()).Which.Should().BeSameAs(other);
        calls.Should().Be(1);
    }

    [Fact]
    public async Task A_lost_connection_is_not_tried_again_and_reads_as_unreachable()
    {
        var calls = 0;
        var lost = new NoHostAvailableException(new Dictionary<IPEndPoint, Exception>());

        var act = () => LimitedRequest.RunAsync(_ =>
        {
            calls++;
            return Task.FromException<string>(lost);
        }, true, Deadline.After(Long), CancellationToken.None);

        (await act.Should().ThrowAsync<DataSourceUnavailableException>()).Which.InnerException.Should().BeSameAs(lost);
        calls.Should().Be(1);
    }

    [Fact]
    public async Task A_statement_that_is_not_idempotent_is_not_tried_again()
    {
        var calls = 0;

        var act = () => LimitedRequest.RunAsync(_ =>
        {
            calls++;
            return Task.FromException<string>(new OverloadedException("busy"));
        }, false, Deadline.After(Long), CancellationToken.None);

        await act.Should().ThrowAsync<OverloadedException>();
        calls.Should().Be(1);
    }

    [Fact]
    public async Task Cancelling_ends_the_wait_between_tries()
    {
        using var cancel = new CancellationTokenSource();

        var act = () => LimitedRequest.RunAsync(_ =>
        {
            cancel.Cancel();
            return Task.FromException<string>(new OverloadedException("busy"));
        }, true, Deadline.After(Long), cancel.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task The_later_error_of_an_abandoned_request_is_observed()
    {
        var unobserved = 0;
        void Count(object? sender, UnobservedTaskExceptionEventArgs e)
        {
            if (e.Exception.InnerExceptions.Any(x => x.Message == "too late"))
                Interlocked.Increment(ref unobserved);
        }

        TaskScheduler.UnobservedTaskException += Count;
        try
        {
            await AbandonAsync();
            for (var i = 0; i < 3; i++)
            {
                GC.Collect();
                GC.WaitForPendingFinalizers();
            }
        }
        finally
        {
            TaskScheduler.UnobservedTaskException -= Count;
        }

        unobserved.Should().Be(0);
    }

    // Its own method, so nothing keeps the abandoned task alive.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async Task AbandonAsync()
    {
        var answer = new TaskCompletionSource<string>();
        var act = () => LimitedRequest.RunAsync(_ => answer.Task, true, Deadline.After(TimeSpan.FromMilliseconds(20)), CancellationToken.None);
        await act.Should().ThrowAsync<TimeoutException>();
        answer.SetException(new InvalidOperationException("too late"));
    }

    [Theory, MemberData(nameof(BusyErrors))]
    public void A_busy_error_is_not_a_refused_continuation_token(Exception busy)
        => CassandraTimeSeriesRepository<SensorReading, SensorKey>.IsRefusedPagingState(busy).Should().BeFalse();

    public static TheoryData<Exception, bool> PagingErrors() => new()
    {
        // What cassandra:5 answers to a paging state it cannot read.
        { new ProtocolErrorException("Invalid value for the paging state"), true },
        { new InvalidQueryException("invalid"), true },
        // A table that is being cleared or a tenant that is gone, in the words of several versions.
        { new InvalidQueryException("table bytlabs_test.positions does not exist"), false },
        { new InvalidQueryException("Keyspace bytlabs_test does not exist"), false },
        { new InvalidQueryException("unconfigured table positions"), false },
        { new ServerErrorException("bug"), false },
        { new UnauthorizedException("no"), false },
        { new UnavailableException(ConsistencyLevel.LocalQuorum, 2, 1), false },
    };

    [Theory, MemberData(nameof(PagingErrors))]
    public void Only_a_refused_paging_state_is_a_refused_continuation_token(Exception error, bool refused)
        => CassandraTimeSeriesRepository<SensorReading, SensorKey>.IsRefusedPagingState(error).Should().Be(refused);
}

public class NextServerRetryPolicyTests
{
    public static TheoryData<Exception, bool, bool> RequestErrors() => new()
    {
        // The error, whether the statement is idempotent, whether the driver goes to the next server.
        { new SocketException(), true, true },
        { new SocketException(), false, false },
        { new IsBootstrappingException("starting"), true, true },
        { new IsBootstrappingException("starting"), false, true },
        { new OverloadedException("busy"), true, false },
        { new OperationTimedOutException(new IPEndPoint(IPAddress.Loopback, 1), 1), true, false },
    };

    [Theory, MemberData(nameof(RequestErrors))]
    public void Goes_to_the_next_server_only_when_the_request_can_be_sent_again(Exception error, bool idempotent, bool next)
    {
        var decision = new NextServerRetryPolicy().OnRequestError(new SimpleStatement("x").SetIdempotence(idempotent), null!, error, 0);

        decision.DecisionType.Should().Be(next ? RetryDecision.RetryDecisionType.Retry : RetryDecision.RetryDecisionType.Rethrow);
        if (next)
            decision.UseCurrentHost.Should().BeFalse();
    }

    [Fact]
    public void Read_and_write_timeouts_are_left_to_the_package()
    {
        var policy = new NextServerRetryPolicy();
        var statement = new SimpleStatement("x").SetIdempotence(true);

        // The two cases the driver's default policy tries again: enough answers without data, and a batch log.
        policy.OnReadTimeout(statement, ConsistencyLevel.LocalQuorum, 2, 2, false, 0)
            .DecisionType.Should().Be(RetryDecision.RetryDecisionType.Rethrow);
        policy.OnWriteTimeout(statement, ConsistencyLevel.LocalQuorum, "BATCH_LOG", 2, 0, 0)
            .DecisionType.Should().Be(RetryDecision.RetryDecisionType.Rethrow);
    }
}

public class ServerCertificateTests
{
    private const SslPolicyErrors UnknownRoot = SslPolicyErrors.RemoteCertificateChainErrors;

    [Fact]
    public void A_certificate_from_an_intermediate_the_server_sent_is_trusted()
    {
        using var pki = new Pki();
        using var sent = Sent(pki.Intermediate);

        CassandraSessionFactory.IsTrusted(pki.Root, pki.Leaf, sent, UnknownRoot).Should().BeTrue();
    }

    [Fact]
    public void A_certificate_with_a_missing_intermediate_is_refused()
    {
        using var pki = new Pki();
        using var sent = Sent();

        CassandraSessionFactory.IsTrusted(pki.Root, pki.Leaf, sent, UnknownRoot).Should().BeFalse();
        CassandraSessionFactory.IsTrusted(pki.Root, pki.Leaf, null, UnknownRoot).Should().BeFalse();
    }

    [Fact]
    public void A_root_the_server_sent_is_not_trusted_for_that()
    {
        using var ours = new Pki();
        using var theirs = new Pki();
        using var sent = Sent(theirs.Intermediate, theirs.Root);

        CassandraSessionFactory.IsTrusted(ours.Root, theirs.Leaf, sent, UnknownRoot).Should().BeFalse();
    }

    [Fact]
    public void A_certificate_for_another_name_is_refused()
    {
        using var pki = new Pki();
        using var sent = Sent(pki.Intermediate);

        CassandraSessionFactory.IsTrusted(pki.Root, pki.Leaf, sent, UnknownRoot | SslPolicyErrors.RemoteCertificateNameMismatch)
            .Should().BeFalse();
    }

    private static X509Chain Sent(params X509Certificate2[] certificates)
    {
        var chain = new X509Chain();
        chain.ChainPolicy.ExtraStore.AddRange(certificates);
        return chain;
    }

    /// <summary>A root, an intermediate signed by it, and a server certificate signed by the intermediate.</summary>
    private sealed class Pki : IDisposable
    {
        private readonly DateTimeOffset _from = DateTimeOffset.UtcNow.AddDays(-1);
        private readonly DateTimeOffset _to = DateTimeOffset.UtcNow.AddDays(1);
        // In the names, so that no two test runs share any.
        private readonly string _id = Guid.NewGuid().ToString("N");

        public Pki()
        {
            using var rootKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            using var intermediateKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            using var leafKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            Root = Request("root", rootKey, isCa: true).CreateSelfSigned(_from, _to);
            Intermediate = Request("intermediate", intermediateKey, isCa: true).Create(Root, _from, _to, [1]);
            using var signer = Intermediate.CopyWithPrivateKey(intermediateKey);
            Leaf = Request("server", leafKey, isCa: false).Create(signer, _from, _to, [2]);
        }

        public X509Certificate2 Root { get; }

        public X509Certificate2 Intermediate { get; }

        public X509Certificate2 Leaf { get; }

        private CertificateRequest Request(string name, ECDsa key, bool isCa)
        {
            var request = new CertificateRequest($"CN={name}-{_id}", key, HashAlgorithmName.SHA256);
            request.CertificateExtensions.Add(new X509BasicConstraintsExtension(isCa, false, 0, true));
            return request;
        }

        public void Dispose()
        {
            Root.Dispose();
            Intermediate.Dispose();
            Leaf.Dispose();
        }
    }
}

public class SessionFactoryConfigTests
{
    [Fact]
    public void AwsSigV4_is_rejected_with_guidance()
    {
        var config = new CassandraDatabaseConfiguration
        {
            ContactPoints = ["cassandra.eu-west-1.amazonaws.com"],
            LocalDatacenter = "eu-west-1",
            Auth = { Mode = CassandraAuthMode.AwsSigV4, Region = "eu-west-1" },
        };

        FluentActions.Invoking(() => new CassandraSessionFactory(config))
            .Should().Throw<NotSupportedException>().WithMessage("*UsernamePassword*");
    }

    [Fact]
    public void Time_limits_have_defaults()
    {
        var config = new CassandraDatabaseConfiguration();

        config.ConnectTimeout.Should().Be(TimeSpan.FromSeconds(2));
        config.RequestTimeout.Should().Be(TimeSpan.FromSeconds(5));
        config.ReconnectDelay.Should().Be(TimeSpan.FromSeconds(10));
        config.Schema.ConnectionWait.Should().Be(TimeSpan.FromSeconds(30));
    }
}
