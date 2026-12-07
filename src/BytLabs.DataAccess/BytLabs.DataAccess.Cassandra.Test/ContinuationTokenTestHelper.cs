using System.Text;
using System.Text.Json.Nodes;

namespace BytLabs.DataAccess.Cassandra.Test;

/// <summary>Builds tokens a client might send back tampered with.</summary>
internal static class ContinuationTokenTestHelper
{
    public static string CorruptPagingState(string token)
    {
        var json = JsonNode.Parse(Encoding.UTF8.GetString(FromBase64Url(token)))!;
        var paging = Convert.FromBase64String(json["p"]!.GetValue<string>());
        for (var i = 0; i < paging.Length; i++)
            paging[i] ^= 0x5A;
        json["p"] = Convert.ToBase64String(paging);
        return Convert.ToBase64String(Encoding.UTF8.GetBytes(json.ToJsonString())).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    }

    private static byte[] FromBase64Url(string value)
    {
        var b = value.Replace('-', '+').Replace('_', '/');
        return Convert.FromBase64String(b.PadRight(b.Length + (4 - b.Length % 4) % 4, '='));
    }
}
