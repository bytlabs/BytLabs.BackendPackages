using System.Net.Sockets;
using BytLabs.Infrastructure.Exceptions;
using Cassandra;

namespace BytLabs.DataAccess.Cassandra.Session;

/// <summary>
/// Sends a request inside a time limit, and again while the server says it is busy.
/// </summary>
internal static class LimitedRequest
{
    /// <summary>The message of the exception for a server that no connection can be made to.</summary>
    internal const string Unreachable = "Cassandra cannot be reached.";

    private static readonly TimeSpan FirstDelay = TimeSpan.FromMilliseconds(50);

    /// <summary>
    /// Runs <paramref name="send"/>, which is given the time left. Turned away as busy it is run again after
    /// 50, 100, 200, 400 ms and so on, each up to half as long again at random, until the next try would be
    /// past the deadline.
    /// </summary>
    /// <param name="send">Sends the request once.</param>
    /// <param name="idempotent">The request may be sent again: a busy server can have done it all the same.</param>
    /// <param name="deadline">The limit for all tries together.</param>
    /// <param name="ct">Ends the wait; a request already sent is left to finish unseen.</param>
    /// <exception cref="TimeoutException">No answer in time. Holds the server's last busy error, if it gave one.</exception>
    /// <exception cref="DataSourceUnavailableException">No server can be reached.</exception>
    public static async Task<T> RunAsync<T>(Func<TimeSpan, Task<T>> send, bool idempotent, Deadline deadline, CancellationToken ct)
    {
        Exception? busy = null;
        for (var delay = FirstDelay; ; delay *= 2)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var left = deadline.Left;
                return await send(left).WithinAsync(left, ct);
            }
            catch (Exception e) when (e is TimeoutException or OperationTimedOutException)
            {
                throw TimedOut(deadline, busy ?? e);
            }
            catch (Exception e) when (idempotent && IsBusy(e))
            {
                busy = e;
            }
            // Not busy, so not tried again: the driver has already gone through every server it knows, and it
            // connects again by itself. Waiting here would hold every caller for as long as an outage lasts.
            catch (Exception e) when (e is NoHostAvailableException or SocketException && !IsBusy(e))
            {
                throw new DataSourceUnavailableException(Unreachable, e);
            }

            var wait = delay * (1 + Random.Shared.NextDouble() / 2);
            if (wait >= deadline.Left)
                throw TimedOut(deadline, busy);
            await Task.Delay(wait, ct);
        }
    }

    /// <summary>
    /// Waits for <paramref name="task"/>, which goes on when the wait ends; an error it has later is observed.
    /// </summary>
    /// <exception cref="TimeoutException"><paramref name="limit"/> has passed.</exception>
    public static Task<T> WithinAsync<T>(this Task<T> task, TimeSpan limit, CancellationToken ct)
        => task.ObserveError().WaitAsync(limit, ct);

    /// <summary>Observes the error <paramref name="task"/> may have after everyone has stopped waiting for it.</summary>
    /// <returns>The same task.</returns>
    public static TTask ObserveError<TTask>(this TTask task) where TTask : Task
    {
        if (!task.IsCompleted)
            _ = task.ContinueWith(static t => _ = t.Exception, CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        return task;
    }

    /// <summary>
    /// The server took the request and had no room for it. Amazon Keyspaces says so with a write or read
    /// timeout. The driver reports a prepare that was turned away as "no host available", with the reasons in it.
    /// </summary>
    private static bool IsBusy(Exception e) => e switch
    {
        WriteTimeoutException or ReadTimeoutException or OverloadedException => true,
        NoHostAvailableException none => none.Errors.Values.Any(error => error != null && IsBusy(error)),
        _ => false
    };

    /// <summary>The error of a request that did not end before its deadline.</summary>
    public static TimeoutException TimedOut(Deadline deadline, Exception cause)
        => new($"Cassandra did not complete the request within {deadline.Limit}.", cause);
}
