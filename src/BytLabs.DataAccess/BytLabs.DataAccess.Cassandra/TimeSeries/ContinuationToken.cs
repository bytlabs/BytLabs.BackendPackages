using System.Text.Json;
using System.Text.Json.Serialization;

namespace BytLabs.DataAccess.Cassandra.TimeSeries;

/// <summary>
/// Where a range read stopped: the bucket to continue in and, when the bucket was cut mid-way,
/// the driver's paging state inside it. Opaque to callers; valid only for the query that produced it.
/// </summary>
internal sealed record ContinuationToken(DateTimeOffset BucketStart, string? PagingState, bool NewestFirst)
{
    private sealed record Wire(
        [property: JsonPropertyName("b")] long Bucket,
        [property: JsonPropertyName("p")] string? Paging,
        [property: JsonPropertyName("o")] string? Order);

    /// <summary>
    /// base64url of <c>{"b":&lt;unix ms&gt;,"p":"&lt;base64 paging state&gt;","o":"n|o"}</c>. The order is
    /// part of the token because a paging state is only valid for the statement that produced it:
    /// replayed against the other sort order it silently returns the wrong rows.
    /// </summary>
    public string Encode()
    {
        var json = JsonSerializer.SerializeToUtf8Bytes(new Wire(BucketStart.ToUnixTimeMilliseconds(), PagingState, NewestFirst ? "n" : "o"));
        return Convert.ToBase64String(json).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    }

    /// <summary>Parses a token produced by <see cref="Encode"/> for a query in the given order.</summary>
    /// <exception cref="ArgumentException">The token is malformed or was issued for the other order.</exception>
    public static ContinuationToken Decode(string token, bool newestFirst)
    {
        try
        {
            var wire = JsonSerializer.Deserialize<Wire>(FromBase64Url(token))
                ?? throw new FormatException("empty token");
            if (wire.Paging != null)
                _ = Convert.FromBase64String(wire.Paging);
            if (wire.Order != (newestFirst ? "n" : "o"))
                throw new FormatException("token was issued for the other order");
            return new ContinuationToken(DateTimeOffset.FromUnixTimeMilliseconds(wire.Bucket), wire.Paging, newestFirst);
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
