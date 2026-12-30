using System.Net.Sockets;
using BytLabs.Infrastructure.Exceptions;
using Cassandra;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace BytLabs.DataAccess.Cassandra.Session;

/// <summary>
/// Starts a source's shared connect when the host starts, so that the first call does not have to wait for all of
/// it. The start neither waits for the connect nor fails with it: later calls try again as they always do.
/// </summary>
internal sealed class CassandraConnectionStarter(
    string source, CassandraSessionFactory sessions, ILogger<CassandraConnectionStarter> logger) : IHostedService
{
    private volatile bool _stopped;

    public Task StartAsync(CancellationToken cancellationToken)
    {
        _ = ConnectAsync();
        return Task.CompletedTask;
    }

    // A connect that is still running is left to the factory, which shuts it down when it is disposed.
    public Task StopAsync(CancellationToken cancellationToken)
    {
        _stopped = true;
        return Task.CompletedTask;
    }

    private async Task ConnectAsync()
    {
        try
        {
            await sessions.SharedConnect();
        }
        catch (Exception e)
        {
            if (_stopped || e is ObjectDisposedException)
                return;
            // Not the exception itself: what Amazon Keyspaces answers can name the user and the AWS account.
            logger.LogWarning(
                "Cassandra data source '{DataSource}' could not connect when the host started ({ErrorKinds}). A later call tries again.",
                source, KindsOf(e));
        }
    }

    /// <summary>The types of an error and its causes, without their messages.</summary>
    internal static string KindsOf(Exception error)
        => string.Join(", ", Causes(error).Where(e => e is not InfrastructureException).Select(KindOf).Distinct());

    private static IEnumerable<Exception> Causes(Exception? error)
    {
        if (error == null)
            return [];
        var servers = error is NoHostAvailableException none ? none.Errors.Values : Enumerable.Empty<Exception>();
        return servers.Append(error.InnerException).SelectMany(Causes).Prepend(error);
    }

    private static string KindOf(Exception error)
        => error is SocketException socket ? $"{error.GetType().FullName} ({socket.SocketErrorCode})" : error.GetType().FullName!;
}
