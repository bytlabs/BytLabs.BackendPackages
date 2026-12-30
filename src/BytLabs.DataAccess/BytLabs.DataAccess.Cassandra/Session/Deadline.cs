using System.Diagnostics;

namespace BytLabs.DataAccess.Cassandra.Session;

/// <summary>
/// The time one call may take in all: every step of it is given what the steps before have left.
/// </summary>
internal readonly struct Deadline
{
    private readonly long _start;

    private Deadline(TimeSpan limit)
    {
        Limit = limit;
        _start = Stopwatch.GetTimestamp();
    }

    /// <summary>The whole time the call was given.</summary>
    public TimeSpan Limit { get; }

    /// <summary>What is left of it, never negative.</summary>
    public TimeSpan Left
    {
        get
        {
            var left = Limit - Stopwatch.GetElapsedTime(_start);
            return left > TimeSpan.Zero ? left : TimeSpan.Zero;
        }
    }

    /// <summary>A deadline <paramref name="limit"/> from now.</summary>
    public static Deadline After(TimeSpan limit) => new(limit);
}
