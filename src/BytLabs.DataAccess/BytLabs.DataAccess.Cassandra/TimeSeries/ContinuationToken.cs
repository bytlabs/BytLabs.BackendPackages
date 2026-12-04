using System.Text.Json;
using System.Text.Json.Serialization;

namespace BytLabs.DataAccess.Cassandra.TimeSeries;

/// <summary>
/// Where a range read stopped: the bucket to continue in and, when the bucket was cut mid-way,
/// the driver's paging state inside it. Opaque to callers; valid only for the query that produced it.
/// </summary>
internal sealed record ContinuationToken(DateTimeOffset BucketStart, string? PagingState)
{
    private sealed record Wire([property: JsonPropertyName("b")] long Bucket, [property: JsonPropertyName("p")] string? Paging);

    /// <summary>base64url of <c>{"b":&lt;unix ms&gt;,"p":"&lt;base64 paging state&gt;"}</c>.</summary>
    public string Encode()
    {
        var json = JsonSerializer.SerializeToUtf8Bytes(new Wire(BucketStart.ToUnixTimeMilliseconds(), PagingState));
        return Convert.ToBase64String(json).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    }

    /// <summary>Parses a token produced by <see cref="Encode"/>.</summary>
    /// <exception cref="ArgumentException">The token is malformed.</exception>
    public static ContinuationToken Decode(string token)
    {
        try
        {
            var wire = JsonSerializer.Deserialize<Wire>(FromBase64Url(token))
                ?? throw new FormatException("empty token");
            if (wire.Paging != null)
                _ = Convert.FromBase64String(wire.Paging);
            return new ContinuationToken(DateTimeOffset.FromUnixTimeMilliseconds(wire.Bucket), wire.Paging);
        }
        catch (Exception ex) when (ex is FormatException or JsonException or ArgumentException or ArgumentOutOfRangeException)
        {
            throw new ArgumentException("Invalid continuation token.", nameof(token), ex);
        }
    }

    private static byte[] FromBase64Url(string value)
    {
        var base64 = value.Replace('-', '+').Replace('_', '/');
        base64 = base64.PadRight(base64.Length + (4 - base64.Length % 4) % 4, '=');
        return Convert.FromBase64String(base64);
    }

    public static string? EncodePaging(byte[]? pagingState) => pagingState == null ? null : Convert.ToBase64String(pagingState);

    public byte[]? PagingBytes => PagingState == null ? null : Convert.FromBase64String(PagingState);
}
