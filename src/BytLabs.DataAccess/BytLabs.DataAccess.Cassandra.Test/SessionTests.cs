using System.Diagnostics;
using System.Net;
using System.Runtime.CompilerServices;
using BytLabs.DataAccess.Cassandra.Configuration;
using BytLabs.DataAccess.Cassandra.Session;
using BytLabs.DataAccess.Cassandra.Tenancy;
using BytLabs.DataAccess.Cassandra.Test.Model;
using BytLabs.DataAccess.Cassandra.TimeSeries;
using BytLabs.Application.DataAccess.TimeSeries;
using BytLabs.Domain.TimeSeries;
using BytLabs.Infrastructure.Exceptions;
using Cassandra;
using FluentAssertions;
using Microsoft.Extensions.Diagnostics.HealthChecks;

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

        result.Status.Should().Be(HealthStatus.Healthy, result.Exception?.ToString());
        (await factory.GetSessionAsync(CancellationToken.None)).Keyspace.Should().BeNullOrEmpty();
    }

    [Fact]
    public async Task Unreachable_server_fails_within_the_request_timeout()
    {
        using var factory = new CassandraSessionFactory(UnreachableConfig());
        var watch = Stopwatch.StartNew();

        var act = () => factory.ExecuteAsync(Ping(), CancellationToken.None);

        (await act.Should().ThrowAsync<InfrastructureException>().WithMessage("Cassandra cannot be reached."))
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

        error.Should().BeOfType<InfrastructureException>();
        watch.Elapsed.Should().BeLessThan(TimeSpan.FromMilliseconds(100));
    }

    [Fact]
    public async Task Callers_do_not_hold_threads_while_connecting()
    {
        // The first call of a process also compiles the code, which is not what is measured.
        using (var warmUp = new CassandraSessionFactory(UnreachableConfig()))
            _ = warmUp.GetSessionAsync(CancellationToken.None).ContinueWith(t => t.Exception);
        using var factory = new CassandraSessionFactory(UnreachableConfig());

        var watch = Stopwatch.StartNew();
        var connecting = factory.GetSessionAsync(CancellationToken.None);
        watch.Stop();

        connecting.IsCompleted.Should().BeFalse();
        watch.Elapsed.Should().BeLessThan(TimeSpan.FromMilliseconds(100));
        await FluentActions.Awaiting(() => connecting).Should().ThrowAsync<InfrastructureException>();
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
        await act.Should().ThrowAsync<InfrastructureException>().WithMessage("Cassandra cannot be reached.");
        relay.Start();

        await SucceedsWithinAsync(act, TimeSpan.FromSeconds(15));
        (await factory.GetSessionAsync(CancellationToken.None)).Should().BeSameAs(session);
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
        watch.Elapsed.Should().BeLessThan(TimeSpan.FromMilliseconds(500));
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

        (await act.Should().ThrowAsync<InfrastructureException>()).Which.InnerException.Should().BeSameAs(lost);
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

    [Fact]
    public void An_unavailable_server_is_not_a_refused_continuation_token()
        => CassandraTimeSeriesRepository<SensorReading, SensorKey>.IsRefusedPagingState(
            new UnavailableException(ConsistencyLevel.LocalQuorum, 2, 1)).Should().BeFalse();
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
    }
}
