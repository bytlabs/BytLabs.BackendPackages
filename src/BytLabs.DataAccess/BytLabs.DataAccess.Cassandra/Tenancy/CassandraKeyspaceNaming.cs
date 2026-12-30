using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using BytLabs.Infrastructure.Exceptions;

namespace BytLabs.DataAccess.Cassandra.Tenancy;

/// <summary>
/// Turns a tenant id into a keyspace name Cassandra accepts unquoted.
/// </summary>
public static class CassandraKeyspaceNaming
{
    /// <summary>The longest keyspace name Cassandra accepts.</summary>
    public const int MaxLength = 48;

    private const int HashLength = 16;

    private static readonly Regex ValidName = new("^[a-z][a-z0-9_]*$", RegexOptions.Compiled);
    private static readonly Regex EndsLikeHash = new("(^|_)[0-9a-f]{16}$", RegexOptions.Compiled);
    private static readonly UTF8Encoding StrictUtf8 = new(false, throwOnInvalidBytes: true);

    /// <summary>
    /// Builds <c>{prefix}_{tenantId}</c>: lowercased, every character outside <c>[a-z0-9]</c>
    /// replaced by <c>_</c>, runs of <c>_</c> collapsed and trimmed; <c>t_</c> is prepended when the
    /// result does not start with a letter.
    /// </summary>
    /// <example><c>("telematics", "acme-logistics")</c> → <c>telematics_acme_logistics</c>; <c>("", "3pl")</c> → <c>t_3pl</c>.</example>
    /// <exception cref="InfrastructureException">The result is empty or longer than 48 characters.</exception>
    public static string Normalize(string prefix, string tenantId)
    {
        var tenantPart = Clean(tenantId ?? string.Empty);
        if (tenantPart.Length == 0)
            throw new InfrastructureException(
                $"Tenant id '{tenantId}' has no character usable in a keyspace name; set Tenants[].Keyspace explicitly for it.");

        var prefixPart = Clean(prefix ?? string.Empty);
        var name = prefixPart.Length == 0 ? tenantPart : $"{prefixPart}_{tenantPart}";
        if (!char.IsAsciiLetterLower(name[0]))
            name = "t_" + name;

        if (name.Length > MaxLength)
            throw new InfrastructureException(
                $"Keyspace name '{name}' is longer than {MaxLength} characters; set Tenants[].Keyspace explicitly for tenant '{tenantId}'.");

        return name;
    }

    /// <summary>
    /// The keyspace name of a tenant that is not listed in configuration. Like <see cref="Normalize"/>,
    /// but never refuses a long or unusual id, and keeps different ids apart: <c>_</c> and the first
    /// 16 hex digits of SHA-256 of the exact id (UTF-8) are added whenever the name alone would not say
    /// which id it came from. The name is cut so that they fit in 48 characters.
    /// </summary>
    /// <remarks>
    /// The digits are added when cleaning changed the id (letter case included), when the name is
    /// longer than 48 characters, when <c>t_</c> had to go in front of the id, and when the id itself
    /// ends like such a name.
    /// </remarks>
    /// <example><c>("telematics", "a_b")</c> → <c>telematics_a_b</c>; <c>("telematics", "a-b")</c> → <c>telematics_a_b_</c> and 16 hex digits.</example>
    /// <exception cref="InfrastructureException">
    /// The tenant id is empty or blank, or has an unpaired surrogate (all of them encode to the same bytes).
    /// </exception>
    public static string ForUnlisted(string prefix, string tenantId)
    {
        if (string.IsNullOrWhiteSpace(tenantId))
            throw new InfrastructureException("A blank tenant id has no keyspace.");

        byte[] bytes;
        try
        {
            bytes = StrictUtf8.GetBytes(tenantId);
        }
        catch (EncoderFallbackException)
        {
            throw new InfrastructureException("A tenant id with an unpaired surrogate has no keyspace.");
        }

        var tenantPart = Clean(tenantId);
        var prefixPart = Clean(prefix ?? string.Empty);
        var name = string.Join('_', new[] { prefixPart, tenantPart }.Where(part => part.Length > 0));
        var needsLetter = name.Length == 0 || !char.IsAsciiLetterLower(name[0]);
        if (needsLetter)
            name = "t_" + name;

        if (tenantPart == tenantId
            && !(needsLetter && prefixPart.Length == 0)
            && !EndsLikeHash.IsMatch(tenantPart)
            && name.Length <= MaxLength)
            return name;

        var hash = Convert.ToHexString(SHA256.HashData(bytes))[..HashLength].ToLowerInvariant();
        var room = MaxLength - HashLength - 1;
        return $"{name[..Math.Min(name.Length, room)].TrimEnd('_')}_{hash}";
    }

    /// <summary>
    /// Checks that a keyspace name is valid as given (no rewriting).
    /// </summary>
    /// <exception cref="InfrastructureException">The name is not <c>[a-z][a-z0-9_]*</c> or is longer than 48 characters.</exception>
    public static void EnsureValid(string keyspace, string tenantId)
    {
        if (string.IsNullOrEmpty(keyspace) || keyspace.Length > MaxLength || !ValidName.IsMatch(keyspace))
            throw new InfrastructureException(
                $"Keyspace '{keyspace}' configured for tenant '{tenantId}' is invalid: it must match [a-z][a-z0-9_]* and be at most {MaxLength} characters.");
    }

    /// <summary>The part of a keyspace name that <paramref name="value"/> turns into.</summary>
    internal static string Clean(string value)
    {
        var sb = new StringBuilder(value.Length);
        foreach (var c in value.ToLowerInvariant())
        {
            var keep = char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c);
            if (keep)
                sb.Append(c);
            else if (sb.Length > 0 && sb[^1] != '_')
                sb.Append('_');
        }

        return sb.ToString().Trim('_');
    }
}
