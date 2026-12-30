using System.Net.Sockets;
using Cassandra;

namespace BytLabs.DataAccess.Cassandra.Session;

/// <summary>
/// The driver's part of trying again: at once on the next server, when a connection broke or the server is
/// still starting. A busy or slow server is left to <see cref="LimitedRequest"/>, so the two never multiply.
/// </summary>
internal sealed class NextServerRetryPolicy : IExtendedRetryPolicy
{
    public RetryDecision OnReadTimeout(IStatement query, ConsistencyLevel cl, int requiredResponses, int receivedResponses, bool dataRetrieved, int nbRetry)
        => RetryDecision.Rethrow();

    public RetryDecision OnWriteTimeout(IStatement query, ConsistencyLevel cl, string writeType, int requiredAcks, int receivedAcks, int nbRetry)
        => RetryDecision.Rethrow();

    public RetryDecision OnUnavailable(IStatement query, ConsistencyLevel cl, int requiredReplica, int aliveReplica, int nbRetry)
        => RetryDecision.Rethrow();

    public RetryDecision OnRequestError(IStatement statement, global::Cassandra.Configuration config, Exception ex, int nbRetry)
        // A broken connection does not say whether the server did the request.
        => ex is IsBootstrappingException || (ex is SocketException && statement?.IsIdempotent == true)
            ? RetryDecision.Retry(null, useCurrentHost: false)
            : RetryDecision.Rethrow();
}
